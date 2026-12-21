using System.Globalization;
using AwA.Arc;
using AwA.Arc.Motion;
using AwAUI.Svg;
using AwAUI.UI;
using Octopus.App.Common;

namespace Octopus.App.Explorer;

/// <summary>Descriptor for a single tab rendered inside <see cref="AwExplorerTabStrip"/>.</summary>
public sealed record AwExplorerTabItem(
    string Key,
    string Label,
    string Tooltip,
    SvgDocument Icon,
    string Slot,
    int? BadgeCount = null,
    string? PluginPanelId = null,
    Action? OnClick = null,
    string? BadgeColorCss = null);

/// <summary>
/// Single-select explorer tab strip (1:1 AwAUI port of Avalonia <c>ExplorerTabGroup</c> + <c>TabLabelReveal</c>).
/// Coordinates BOTH:
/// <list type="bullet">
///   <item>
///     A gliding selection pill (<c>data-slot="explorer-tab-indicator"</c>) animating <c>X</c> and <c>Width</c>
///     simultaneously on <see cref="ArcSpring.Settle"/> (<c>0.33s</c>, bounce <c>0</c>) toward the predicted settled
///     rectangle of the newly selected tab so intermediate label collapse/expand frames never jitter or cancel the glide.
///   </item>
///   <item>
///     Per-tab horizontal label reveal (<c>TabLabelReveal</c>) on the same <see cref="ArcSpring.Settle"/> spring:
///     only the selected tab expands its label while inactive tabs stay icon-only (plus compact count badge),
///     animating clip width <c>0 &lt;-&gt; LeadGap(5) + labelWidth</c>, inner text <c>translateX(-4px -&gt; 0)</c>,
///     and opacity <c>clamp((p - 0.10) / 0.75, 0, 1)</c>.
///   </item>
/// </list>
/// Snaps cleanly under <see cref="ArcMotionLevel.Reduced"/> / <see cref="ArcMotionLevel.Off"/> or headless runs
/// without an explicit <see cref="ManualUIClock"/> so unit tests remain deterministic and leak-free.
/// </summary>
public sealed class AwExplorerTabStrip : Component
{
    /// <summary>Shared bounce-free spring (<see cref="ArcSpring.Settle"/>: visualDuration 0.33s, bounce 0).</summary>
    public const ArcSpring TabSpring = ArcSpring.Settle;

    /// <summary>Leading horizontal space (px) between the tab icon and label text when expanded.</summary>
    public const double LeadGap = 5.0;

    /// <summary>Horizontal slide distance (px) of the label text as it reveals (<c>-4px -&gt; 0</c>).</summary>
    public const double LabelSlideOffset = 4.0;

    private const double TabGap = 2.0;
    private const double MinTabWidth = 24.0;
    private const double RectEpsilon = 0.5;

    private readonly Ref<Element> _trackInnerRef = new();
    private readonly Ref<Element> _pillRef = new();
    private readonly Dictionary<string, TabVisualState> _tabStates = new(StringComparer.Ordinal);
    private readonly List<string> _lastTabKeys = [];
    private MotionValue? _pillX;
    private MotionValue? _pillW;
    private double _targetX;
    private double _targetY;
    private double _targetWidth;
    private double _targetHeight;
    private bool _placed;
    private bool _gliding;
    private bool _layoutSyncScheduled;
    private string _lastActiveKey = string.Empty;

    /// <summary>Ordered tab descriptors to display inside the strip.</summary>
    public IReadOnlyList<AwExplorerTabItem> Items { get; set; } = [];

    /// <summary>Key of the currently selected tab.</summary>
    public string ActiveKey { get; set; } = string.Empty;

    /// <summary>Optional test clock override for deterministic headless animation tests.</summary>
    public UIClock? ClockOverride { get; set; }

    /// <summary>Optional motion level override for deterministic tests.</summary>
    public Func<ArcMotionLevel>? MotionLevelOverride { get; set; }

    /// <summary>True while any tab label is mid-reveal spring animation.</summary>
    public bool IsLabelAnimating => AnyLabelAnimating();

    /// <summary>True while the gliding selection pill is currently animating.</summary>
    public bool IsPillGliding => _pillX?.IsAnimating == true || _pillW?.IsAnimating == true;

    /// <summary>Current animated horizontal offset (px) of the gliding selection pill.</summary>
    public double IndicatorX => _pillX?.Peek() ?? 0.0;

    /// <summary>Current animated width (px) of the gliding selection pill.</summary>
    public double IndicatorWidth => _pillW?.Peek() ?? 0.0;

    /// <summary>Predicted/settled target horizontal offset (px) of the gliding selection pill.</summary>
    public double TargetIndicatorX => _targetX;

    /// <summary>Predicted/settled target width (px) of the gliding selection pill.</summary>
    public double TargetIndicatorWidth => _targetWidth;

    /// <summary>Raised once all running tab label reveal springs have settled.</summary>
    public event Action? LabelsSettled;

    /// <summary>Computes Avalonia <c>TabLabelReveal</c> opacity: <c>p &lt;= 0.001 ? 0 : clamp((p - 0.10) / 0.75, 0, 1)</c>.</summary>
    public static double ComputeLabelOpacity(double openness)
    {
        var p = Math.Clamp(openness, 0.0, 1.0);
        return p <= 0.001 ? 0.0 : Math.Clamp((p - 0.10) / 0.75, 0.0, 1.0);
    }

    /// <summary>Computes Avalonia <c>TabLabelReveal</c> horizontal text slide: <c>-4px * (1 - p)</c>.</summary>
    public static double ComputeLabelSlideX(double openness)
    {
        var p = Math.Clamp(openness, 0.0, 1.0);
        return -LabelSlideOffset * (1.0 - p);
    }

    /// <summary>Returns the current normalized label reveal openness (<c>0..1</c>) for a given tab key.</summary>
    public double GetLabelOpenness(string key) =>
        _tabStates.TryGetValue(key, out var state) ? Math.Clamp(state.Openness.Peek(), 0.0, 1.0) : 0.0;

    protected override void OnMount()
    {
        AwExplorerStyles.EnsureRegistered();
        _pillX = new MotionValue(0.0) { OnUpdate = _ => ApplyPill() };
        _pillW = new MotionValue(0.0) { OnUpdate = _ => ApplyPill() };
        _placed = false;
        _gliding = false;
        _layoutSyncScheduled = false;
        _lastActiveKey = ActiveKey;
        RebuildTabStatesSnapped();
        ScheduleLayoutSync();
    }

    protected override void OnUnmount()
    {
        _layoutSyncScheduled = false;
        _placed = false;
        _gliding = false;

        if (_pillX is not null)
        {
            _pillX.OnUpdate = null;
            _pillX.Dispose();
            _pillX = null;
        }

        if (_pillW is not null)
        {
            _pillW.OnUpdate = null;
            _pillW.Dispose();
            _pillW = null;
        }

        foreach (var state in _tabStates.Values)
        {
            state.Dispose();
        }

        _tabStates.Clear();
        _lastTabKeys.Clear();
    }

    protected override Node Build()
    {
        AwExplorerStyles.EnsureRegistered();
        EnsureTabStatesForCurrentItems();

        var pillOpacity = _placed ? "1" : "0";
        var pillX = _pillX?.Peek() ?? 0.0;
        var pillW = Math.Max(0.0, _pillW?.Peek() ?? 0.0);
        var pillStyle = _placed
            ? FormattableString.Invariant(
                $"opacity:{pillOpacity};top:{_targetY:0.##}px;height:{Math.Max(0.0, _targetHeight):0.##}px;width:{pillW:0.##}px;transform:translateX({pillX:0.##}px);")
            : "opacity:0;width:0px;";

        var innerChildren = new NodeList
        {
            new Div
            {
                Key = "indicator",
                Ref = _pillRef,
                Class = "octopus-explorer-tab-pill",
                Style = pillStyle,
                Attributes =
                {
                    ["data-slot"] = "explorer-tab-indicator",
                    ["data-active-key"] = ActiveKey,
                },
            },
        };

        for (var i = 0; i < Items.Count; i++)
        {
            var item = Items[i];
            var state = _tabStates[item.Key];
            var isActive = string.Equals(item.Key, ActiveKey, StringComparison.Ordinal);
            var isAnimating = state.Openness.IsAnimating;
            var openness = isAnimating
                ? Math.Clamp(state.Openness.Peek(), 0.0, 1.0)
                : (isActive ? 1.0 : 0.0);
            var labelOpacity = ComputeLabelOpacity(openness);
            var labelSlideX = ComputeLabelSlideX(openness);

            string clipStyle;
            if (isAnimating)
            {
                var width = state.ExpandedWidth > 0.0 ? state.ExpandedWidth * openness : 0.0;
                clipStyle = FormattableString.Invariant($"width:{width:0.##}px;");
            }
            else if (openness <= 0.001)
            {
                clipStyle = "width:0px;";
            }
            else
            {
                clipStyle = "width:auto;";
            }

            var innerTransform = Math.Abs(labelSlideX) <= 0.01
                ? "none"
                : FormattableString.Invariant($"translateX({labelSlideX:0.##}px)");
            var innerStyle = FormattableString.Invariant(
                $"opacity:{labelOpacity:0.###};transform:{innerTransform};");

            var labelClip = new Div
            {
                Key = $"{item.Key}:clip",
                Ref = state.LabelClipRef,
                Class = "octopus-explorer-tab-label-clip",
                Style = clipStyle,
                Attributes =
                {
                    ["data-slot"] = $"{item.Slot}-label",
                    ["data-expanded"] = isActive ? "true" : "false",
                },
                Children =
                {
                    new Span
                    {
                        Key = $"{item.Key}:inner",
                        Ref = state.LabelInnerRef,
                        Class = "octopus-explorer-tab-label-text",
                        Style = innerStyle,
                        Children = { new Text(item.Label) },
                    },
                },
            };

            var buttonChildren = new NodeList
            {
                new Icon { Document = item.Icon, Size = "13px" },
                labelClip,
            };

            if (item.BadgeCount is > 0)
            {
                var badgeText = item.BadgeCount.Value > 99
                    ? "99+"
                    : item.BadgeCount.Value.ToString(CultureInfo.InvariantCulture);
                var badgeSpan = new Span
                {
                    Class = "octopus-explorer-tab-count",
                    Attributes = { ["data-slot"] = $"{item.Slot}-count" },
                    Children = { new Text(badgeText) },
                };

                if (!string.IsNullOrWhiteSpace(item.BadgeColorCss))
                {
                    badgeSpan.Style = $"color:{item.BadgeColorCss};";
                    badgeSpan.Attributes["data-badge-color"] = item.BadgeColorCss!;
                }

                buttonChildren.Add(badgeSpan);
            }

            var onClick = item.OnClick;
            var button = new Div
            {
                Key = item.Key,
                Ref = state.ButtonRef,
                Class = isActive ? "octopus-explorer-tab-btn active" : "octopus-explorer-tab-btn",
                OnClick = _ => onClick?.Invoke(),
                Attributes =
                {
                    ["data-slot"] = item.Slot,
                    ["data-tab-key"] = item.Key,
                    ["data-active"] = isActive ? "true" : "false",
                    ["title"] = item.Tooltip,
                    ["aria-label"] = item.Tooltip,
                },
                Children = buttonChildren,
            };

            if (!string.IsNullOrWhiteSpace(item.PluginPanelId))
            {
                button.Attributes["data-plugin-panel-id"] = item.PluginPanelId!;
            }

            innerChildren.Add(button);
        }

        return new Div
        {
            Class = "octopus-explorer-tab-track",
            Attributes =
            {
                ["data-slot"] = "explorer-tab-strip",
                ["data-active-key"] = ActiveKey,
            },
            Children =
            {
                new Div
                {
                    Ref = _trackInnerRef,
                    Class = "octopus-explorer-tab-inner",
                    Children = innerChildren,
                },
            },
        };
    }

    protected override bool PropsEqual(Component other) => false;

    protected override void AdoptProps(Component other)
    {
        var o = (AwExplorerTabStrip)other;
        var structureChanged = !TabKeysEqual(_lastTabKeys, o.Items);
        var activeChanged = !string.Equals(_lastActiveKey, o.ActiveKey, StringComparison.Ordinal);

        Items = o.Items;
        ActiveKey = o.ActiveKey;
        ClockOverride = o.ClockOverride;
        MotionLevelOverride = o.MotionLevelOverride;

        if (!IsMounted)
        {
            _lastActiveKey = ActiveKey;
            RebuildTabStatesSnapped();
            return;
        }

        if (structureChanged)
        {
            // Structural change (project switch, git detection, plugin overflow): snap labels and pill without a spurious glide.
            _lastActiveKey = ActiveKey;
            RebuildTabStatesSnapped();
            _placed = false;
            _gliding = false;
            ScheduleLayoutSync();
            return;
        }

        UpdateTabLabelMetadata();

        if (activeChanged)
        {
            _lastActiveKey = ActiveKey;
            HandleSelectionChanged();
        }
        else
        {
            ScheduleLayoutSync();
        }
    }

    private void HandleSelectionChanged()
    {
        var level = AwProjectSwitchMotion.ResolveEffectiveMotionLevel(Root, MotionLevelOverride, ClockOverride);
        var clock = ClockOverride ?? Root?.Clock;
        var shouldAnimate = _placed && level == ArcMotionLevel.Full && clock is not null;

        if (!shouldAnimate)
        {
            SnapAllLabels(ActiveKey);
            _gliding = false;
            ScheduleLayoutSync();
            return;
        }

        // Measure every tab's natural label width from the currently laid-out DOM before starting springs.
        MeasureAllExpandedWidths();

        for (var i = 0; i < Items.Count; i++)
        {
            var item = Items[i];
            if (!_tabStates.TryGetValue(item.Key, out var state))
            {
                continue;
            }

            var targetExpanded = string.Equals(item.Key, ActiveKey, StringComparison.Ordinal);
            var target = targetExpanded ? 1.0 : 0.0;
            if (state.IsTargetExpanded == targetExpanded && !state.Openness.IsAnimating && Math.Abs(state.Openness.Peek() - target) <= 0.001)
            {
                continue;
            }

            AnimateLabel(state, targetExpanded, clock!);
        }

        if (TryComputeTargetRect(ActiveKey, predicted: true, out var predicted))
        {
            StartPillGlide(predicted, clock!);
        }
        else
        {
            ScheduleLayoutSync();
        }
    }

    private void AnimateLabel(TabVisualState state, bool expanded, UIClock clock)
    {
        var target = expanded ? 1.0 : 0.0;
        var expandedWidth = state.EnsureExpandedWidth();
        if (expandedWidth <= 0.0)
        {
            SnapLabel(state, expanded);
            return;
        }

        state.IsTargetExpanded = expanded;
        var generation = ++state.Generation;
        var current = Math.Clamp(state.Openness.Peek(), 0.0, 1.0);
        ApplyLabelVisual(state, current, isAnimating: true);

        state.Openness.AnimateTo(
            clock,
            target,
            TabSpring,
            initialVelocity: null,
            onSettled: () =>
            {
                if (!IsMounted || generation != state.Generation)
                {
                    return;
                }

                ApplyLabelVisual(state, target, isAnimating: false);
                ScheduleLayoutSync();
                if (!AnyLabelAnimating())
                {
                    LabelsSettled?.Invoke();
                }
            });
    }

    private void StartPillGlide(TabRect target, UIClock clock)
    {
        if (_pillX is null || _pillW is null)
        {
            return;
        }

        _gliding = true;
        _placed = true;
        _targetX = target.X;
        _targetY = target.Y;
        _targetWidth = target.Width;
        _targetHeight = target.Height;

        _pillX.AnimateTo(clock, target.X, TabSpring, initialVelocity: null, onSettled: OnPillAxisSettled);
        _pillW.AnimateTo(clock, target.Width, TabSpring, initialVelocity: null, onSettled: OnPillAxisSettled);
        ApplyPill();
    }

    private void OnPillAxisSettled()
    {
        if (!IsMounted)
        {
            return;
        }

        if (!IsPillGliding && !AnyLabelAnimating())
        {
            _gliding = false;
            ScheduleLayoutSync();
        }
    }

    private void ScheduleLayoutSync()
    {
        if (!IsMounted || _layoutSyncScheduled || Root is null)
        {
            return;
        }

        _layoutSyncScheduled = true;
        Root.RequestAfterLayout(SyncAfterLayout);
    }

    private void SyncAfterLayout()
    {
        _layoutSyncScheduled = false;
        if (!IsMounted || _pillX is null || _pillW is null)
        {
            return;
        }

        MeasureAllExpandedWidths();

        var selectedIndex = FindActiveIndex(ActiveKey);
        if (selectedIndex < 0)
        {
            HidePill();
            return;
        }

        if (!_placed)
        {
            if (!TryComputeTargetRect(ActiveKey, predicted: false, out var initial))
            {
                return;
            }

            SnapPill(initial);
            ApplyAllSnappedLabels();
            return;
        }

        var labelsAnimating = AnyLabelAnimating();
        if (_gliding || labelsAnimating)
        {
            var level = AwProjectSwitchMotion.ResolveEffectiveMotionLevel(Root, MotionLevelOverride, ClockOverride);
            var clock = ClockOverride ?? Root?.Clock;

            if (labelsAnimating)
            {
                // Mid-transition: only retarget if the predicted final destination itself moved (e.g., a count badge changed).
                if (TryComputeTargetRect(ActiveKey, predicted: true, out var predicted) && !RectsClose(predicted, CurrentTargetRect))
                {
                    if (level == ArcMotionLevel.Full && clock is not null)
                    {
                        StartPillGlide(predicted, clock);
                    }
                    else
                    {
                        SnapPill(predicted);
                    }
                }

                return;
            }

            // Labels have settled: ensure settled label visual overrides are locked in and reconcile against real bounds.
            ApplyAllSnappedLabels();
            _gliding = false;
            if (TryComputeTargetRect(ActiveKey, predicted: false, out var finalRect) && !RectsClose(finalRect, CurrentTargetRect))
            {
                if (level == ArcMotionLevel.Full && clock is not null)
                {
                    StartPillGlide(finalRect, clock);
                }
                else
                {
                    SnapPill(finalRect);
                }
            }

            return;
        }

        // Settled layout change (reduced-motion switch, badge count update, font/density change): stay locked to the button.
        ApplyAllSnappedLabels();
        if (TryComputeTargetRect(ActiveKey, predicted: false, out var actual))
        {
            var currentVisualRect = new TabRect(_pillX.Peek(), _targetY, _pillW.Peek(), _targetHeight);
            if (!RectsClose(actual, CurrentTargetRect) || !RectsClose(actual, currentVisualRect))
            {
                SnapPill(actual);
            }
        }
    }

    private TabRect CurrentTargetRect => new(_targetX, _targetY, _targetWidth, _targetHeight);

    private bool TryComputeTargetRect(string key, bool predicted, out TabRect rect)
    {
        rect = default;
        var trackInnerEl = _trackInnerRef.Current;
        if (trackInnerEl is null)
        {
            return false;
        }

        var selectedIndex = FindActiveIndex(key);
        if (selectedIndex < 0)
        {
            return false;
        }

        var selectedItem = Items[selectedIndex];
        if (!_tabStates.TryGetValue(selectedItem.Key, out var selectedState)
            || selectedState.ButtonRef.Current is not { } selectedBtnEl)
        {
            return false;
        }

        var trackRect = trackInnerEl.GetBoundingRect();
        var selectedBtnRect = selectedBtnEl.GetBoundingRect();
        if (selectedBtnRect.Width <= 0.0 || selectedBtnRect.Height <= 0.0)
        {
            return false;
        }

        var selectedOriginX = selectedBtnRect.X - trackRect.X;
        var selectedOriginY = selectedBtnRect.Y - trackRect.Y;

        if (!predicted)
        {
            rect = new TabRect(selectedOriginX, selectedOriginY, selectedBtnRect.Width, selectedBtnRect.Height);
            return true;
        }

        var hasOrigin = false;
        var x = 0.0;

        for (var i = 0; i < Items.Count; i++)
        {
            var item = Items[i];
            if (!_tabStates.TryGetValue(item.Key, out var state)
                || state.ButtonRef.Current is not { } btnEl)
            {
                return false;
            }

            var btnRect = btnEl.GetBoundingRect();
            if (btnRect.Width <= 0.0)
            {
                return false;
            }

            if (!hasOrigin)
            {
                x = btnRect.X - trackRect.X;
                hasOrigin = true;
            }

            var currentClipWidth = state.LabelClipRef.Current?.GetBoundingRect().Width ?? 0.0;
            var baseWidth = Math.Max(0.0, btnRect.Width - currentClipWidth);
            var targetLabelWidth = i == selectedIndex ? state.EnsureExpandedWidth() : 0.0;
            var finalWidth = Math.Max(MinTabWidth, baseWidth + targetLabelWidth);

            if (i == selectedIndex)
            {
                rect = new TabRect(x, selectedOriginY, finalWidth, selectedBtnRect.Height);
                return true;
            }

            x += finalWidth + TabGap;
        }

        return false;
    }

    private void SnapPill(TabRect rect)
    {
        if (_pillX is null || _pillW is null)
        {
            return;
        }

        _targetX = rect.X;
        _targetY = rect.Y;
        _targetWidth = rect.Width;
        _targetHeight = rect.Height;
        _placed = true;
        _gliding = false;
        _pillX.Jump(rect.X);
        _pillW.Jump(rect.Width);
        ApplyPill();
    }

    private void HidePill()
    {
        _placed = false;
        _gliding = false;
        if (_pillRef.Current is { } pillEl)
        {
            pillEl.SetStyleOverride("opacity", "0");
        }
    }

    private void ApplyPill()
    {
        if (_pillRef.Current is not { } pillEl || _pillX is null || _pillW is null)
        {
            return;
        }

        if (!_placed)
        {
            pillEl.SetStyleOverride("opacity", "0");
            return;
        }

        var x = _pillX.Peek();
        var w = Math.Max(0.0, _pillW.Peek());
        pillEl.SetStyleOverride("opacity", "1");
        pillEl.SetStyleOverride("top", FormattableString.Invariant($"{_targetY:0.##}px"));
        pillEl.SetStyleOverride("height", FormattableString.Invariant($"{Math.Max(0.0, _targetHeight):0.##}px"));
        pillEl.SetStyleOverride("width", FormattableString.Invariant($"{w:0.##}px"));
        pillEl.SetStyleOverride("transform", FormattableString.Invariant($"translateX({x:0.##}px)"));
    }

    private void ApplyLabelVisual(TabVisualState state, double openness, bool isAnimating)
    {
        var p = Math.Clamp(openness, 0.0, 1.0);
        if (state.LabelClipRef.Current is { } clipEl)
        {
            if (isAnimating)
            {
                var width = state.EnsureExpandedWidth() * p;
                clipEl.SetStyleOverride("width", FormattableString.Invariant($"{Math.Max(0.0, width):0.##}px"));
            }
            else if (p <= 0.001)
            {
                clipEl.SetStyleOverride("width", "0px");
            }
            else
            {
                // Explicitly set "auto" (never null) so a stale inline style="width:0px;" from Build()
                // captured at animation start can never re-expose and collapse the active tab label.
                clipEl.SetStyleOverride("width", "auto");
            }
        }

        if (state.LabelInnerRef.Current is { } innerEl)
        {
            var opacity = ComputeLabelOpacity(p);
            var slide = ComputeLabelSlideX(p);
            innerEl.SetStyleOverride("opacity", opacity.ToString("0.###", CultureInfo.InvariantCulture));
            innerEl.SetStyleOverride(
                "transform",
                Math.Abs(slide) <= 0.01
                    ? "none"
                    : FormattableString.Invariant($"translateX({slide:0.##}px)"));
        }
    }

    private void SnapLabel(TabVisualState state, bool expanded)
    {
        state.Generation++;
        state.IsTargetExpanded = expanded;
        var value = expanded ? 1.0 : 0.0;
        state.Openness.Jump(value);
        ApplyLabelVisual(state, value, isAnimating: false);
    }

    private void SnapAllLabels(string activeKey)
    {
        for (var i = 0; i < Items.Count; i++)
        {
            var item = Items[i];
            if (_tabStates.TryGetValue(item.Key, out var state))
            {
                SnapLabel(state, string.Equals(item.Key, activeKey, StringComparison.Ordinal));
            }
        }
    }

    private void ApplyAllSnappedLabels()
    {
        for (var i = 0; i < Items.Count; i++)
        {
            var item = Items[i];
            if (_tabStates.TryGetValue(item.Key, out var state) && !state.Openness.IsAnimating)
            {
                var isActive = string.Equals(item.Key, ActiveKey, StringComparison.Ordinal);
                var expected = isActive ? 1.0 : 0.0;
                if (Math.Abs(state.Openness.Peek() - expected) > 0.001)
                {
                    state.IsTargetExpanded = isActive;
                    state.Openness.Jump(expected);
                }

                ApplyLabelVisual(state, expected, isAnimating: false);
            }
        }
    }

    private void MeasureAllExpandedWidths()
    {
        for (var i = 0; i < Items.Count; i++)
        {
            if (_tabStates.TryGetValue(Items[i].Key, out var state))
            {
                _ = state.EnsureExpandedWidth();
            }
        }
    }

    private bool AnyLabelAnimating()
    {
        for (var i = 0; i < Items.Count; i++)
        {
            if (_tabStates.TryGetValue(Items[i].Key, out var state) && state.Openness.IsAnimating)
            {
                return true;
            }
        }

        return false;
    }

    private int FindActiveIndex(string key)
    {
        for (var i = 0; i < Items.Count; i++)
        {
            if (string.Equals(Items[i].Key, key, StringComparison.Ordinal))
            {
                return i;
            }
        }

        return -1;
    }

    private void EnsureTabStatesForCurrentItems()
    {
        for (var i = 0; i < Items.Count; i++)
        {
            var item = Items[i];
            if (!_tabStates.ContainsKey(item.Key))
            {
                var expanded = string.Equals(item.Key, ActiveKey, StringComparison.Ordinal);
                _tabStates[item.Key] = CreateTabState(item, expanded);
            }
        }
    }

    private void RebuildTabStatesSnapped()
    {
        var activeKeys = new HashSet<string>(StringComparer.Ordinal);
        _lastTabKeys.Clear();

        for (var i = 0; i < Items.Count; i++)
        {
            var item = Items[i];
            activeKeys.Add(item.Key);
            _lastTabKeys.Add(item.Key);

            var expanded = string.Equals(item.Key, ActiveKey, StringComparison.Ordinal);
            if (_tabStates.TryGetValue(item.Key, out var existing))
            {
                if (!string.Equals(existing.LastLabel, item.Label, StringComparison.Ordinal))
                {
                    existing.LastLabel = item.Label;
                    existing.ExpandedWidth = 0.0;
                }

                SnapLabel(existing, expanded);
            }
            else
            {
                _tabStates[item.Key] = CreateTabState(item, expanded);
            }
        }

        if (_tabStates.Count > activeKeys.Count)
        {
            foreach (var staleKey in _tabStates.Keys.Where(k => !activeKeys.Contains(k)).ToList())
            {
                if (_tabStates.Remove(staleKey, out var removed))
                {
                    removed.Dispose();
                }
            }
        }
    }

    private void UpdateTabLabelMetadata()
    {
        for (var i = 0; i < Items.Count; i++)
        {
            var item = Items[i];
            if (_tabStates.TryGetValue(item.Key, out var state)
                && !string.Equals(state.LastLabel, item.Label, StringComparison.Ordinal))
            {
                state.LastLabel = item.Label;
                state.ExpandedWidth = 0.0;
            }
        }
    }

    private TabVisualState CreateTabState(AwExplorerTabItem item, bool expanded)
    {
        TabVisualState? created = null;
        var motion = new MotionValue(expanded ? 1.0 : 0.0)
        {
            OnUpdate = value =>
            {
                if (created is not null && IsMounted)
                {
                    ApplyLabelVisual(created, value, isAnimating: created.Openness.IsAnimating);
                }
            },
        };

        created = new TabVisualState(item.Key, item.Label, motion, expanded);
        return created;
    }

    private static bool TabKeysEqual(List<string> previous, IReadOnlyList<AwExplorerTabItem> next)
    {
        if (previous.Count != next.Count)
        {
            return false;
        }

        for (var i = 0; i < next.Count; i++)
        {
            if (!string.Equals(previous[i], next[i].Key, StringComparison.Ordinal))
            {
                return false;
            }
        }

        return true;
    }

    private static bool RectsClose(TabRect a, TabRect b) =>
        Math.Abs(a.X - b.X) <= RectEpsilon
        && Math.Abs(a.Y - b.Y) <= RectEpsilon
        && Math.Abs(a.Width - b.Width) <= RectEpsilon
        && Math.Abs(a.Height - b.Height) <= RectEpsilon;

    private readonly record struct TabRect(double X, double Y, double Width, double Height);

    private sealed class TabVisualState(string key, string label, MotionValue openness, bool expanded) : IDisposable
    {
        public string Key { get; } = key;
        public string LastLabel { get; set; } = label;
        public MotionValue Openness { get; } = openness;
        public Ref<Element> ButtonRef { get; } = new();
        public Ref<Element> LabelClipRef { get; } = new();
        public Ref<Element> LabelInnerRef { get; } = new();
        public double ExpandedWidth { get; set; }
        public bool IsTargetExpanded { get; set; } = expanded;
        public int Generation { get; set; }

        public double EnsureExpandedWidth()
        {
            if (LabelInnerRef.Current is { } innerEl)
            {
                var width = innerEl.GetBoundingRect().Width;
                if (width > 0.0)
                {
                    ExpandedWidth = width;
                }
            }

            return ExpandedWidth;
        }

        public void Dispose()
        {
            Generation++;
            Openness.OnUpdate = null;
            Openness.Dispose();
        }
    }
}
