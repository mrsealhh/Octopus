using System.Text;
using AwA.Arc;
using AwAUI.UI;
using CommunityToolkit.Mvvm.ComponentModel;
using Octopus.App.Localization;
using Octopus.Core.Settings;
using Octopus.Storage;
using ArcButton = AwA.Arc.Button;

namespace Octopus.App.Shell;

public sealed record LayoutSectionItem(string Id, string Title, bool IsVisible, bool IsPlugin = false, string? PluginBadge = null);

public sealed record LayoutToggleItem(string Id, string Title, bool IsVisible, bool IsPlugin = false, string? PluginBadge = null);

/// <summary>
/// Observable state model for <see cref="LayoutCustomizerPanel"/> backed by <see cref="WorkbenchLayoutSettings"/>.
/// Supports presets (<c>classic</c>, <c>codex</c>, <c>focus</c>), sidebar styles, slot toggles,
/// section ordering, and JSON preview without reflection (NativeAOT-safe).
/// </summary>
public sealed partial class LayoutCustomizerState : ObservableObject
{
    private static readonly string[] DefaultSectionOrder = ["projects", "recent", "bots"];

    private readonly ISettingsStore? _settings;
    private readonly List<LayoutSectionItem> _sections = [];
    private readonly List<LayoutToggleItem> _projectMenuItems = [];
    private readonly List<LayoutToggleItem> _statusBarItems = [];

    [ObservableProperty]
    private bool _isOpen;

    [ObservableProperty]
    private string _activePreset = WorkbenchLayoutPresets.Classic;

    [ObservableProperty]
    private string _sidebarMode = SidebarLayoutModes.Classic;

    [ObservableProperty]
    private bool _showActivityBar = true;

    [ObservableProperty]
    private bool _showPrimarySidebar = true;

    [ObservableProperty]
    private bool _showSecondarySidebar;

    [ObservableProperty]
    private bool _showStatusBar;

    [ObservableProperty]
    private bool _isJsonPreviewOpen;

    public LayoutCustomizerState(ISettingsStore? settings = null)
    {
        _settings = settings;
        LoadFromSettings();
    }

    public IReadOnlyList<LayoutSectionItem> Sections => _sections;

    public IReadOnlyList<LayoutToggleItem> ProjectMenuItems => _projectMenuItems;

    public IReadOnlyList<LayoutToggleItem> StatusBarItems => _statusBarItems;

    public event EventHandler? Changed;

    public void Open()
    {
        IsOpen = true;
        Changed?.Invoke(this, EventArgs.Empty);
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

    public void ApplyPreset(string preset)
    {
        ActivePreset = preset;
        switch (preset)
        {
            case WorkbenchLayoutPresets.Codex:
                ShowActivityBar = false;
                ShowPrimarySidebar = true;
                SidebarMode = SidebarLayoutModes.CodexTree;
                ShowStatusBar = false;
                break;
            case WorkbenchLayoutPresets.Focus:
                ShowActivityBar = false;
                ShowPrimarySidebar = false;
                ShowSecondarySidebar = false;
                ShowStatusBar = false;
                break;
            default:
                ActivePreset = WorkbenchLayoutPresets.Classic;
                ShowActivityBar = true;
                ShowPrimarySidebar = true;
                SidebarMode = SidebarLayoutModes.Classic;
                break;
        }

        PersistAndNotify();
    }

    public void SetSidebarMode(string mode)
    {
        SidebarMode = mode;
        ActivePreset = WorkbenchLayoutPresets.Custom;
        PersistAndNotify();
    }

    public void ToggleActivityBar()
    {
        ShowActivityBar = !ShowActivityBar;
        ActivePreset = WorkbenchLayoutPresets.Custom;
        PersistAndNotify();
    }

    public void TogglePrimarySidebar()
    {
        ShowPrimarySidebar = !ShowPrimarySidebar;
        ActivePreset = WorkbenchLayoutPresets.Custom;
        PersistAndNotify();
    }

    public void ToggleSecondarySidebar()
    {
        ShowSecondarySidebar = !ShowSecondarySidebar;
        PersistAndNotify();
    }

    public void ToggleStatusBar()
    {
        ShowStatusBar = !ShowStatusBar;
        PersistAndNotify();
    }

    public void ToggleSectionVisibility(string sectionId)
    {
        var idx = _sections.FindIndex(s => string.Equals(s.Id, sectionId, StringComparison.Ordinal));
        if (idx < 0)
        {
            return;
        }

        _sections[idx] = _sections[idx] with { IsVisible = !_sections[idx].IsVisible };
        PersistAndNotify();
    }

    public void MoveSection(string sectionId, int delta)
    {
        var idx = _sections.FindIndex(s => string.Equals(s.Id, sectionId, StringComparison.Ordinal));
        if (idx < 0)
        {
            return;
        }

        var next = idx + delta;
        if (next < 0 || next >= _sections.Count)
        {
            return;
        }

        (_sections[idx], _sections[next]) = (_sections[next], _sections[idx]);
        PersistAndNotify();
    }

    public void ToggleProjectMenuItem(string itemId)
    {
        var idx = _projectMenuItems.FindIndex(i => string.Equals(i.Id, itemId, StringComparison.Ordinal));
        if (idx < 0)
        {
            return;
        }

        _projectMenuItems[idx] = _projectMenuItems[idx] with { IsVisible = !_projectMenuItems[idx].IsVisible };
        PersistAndNotify();
    }

    public void ToggleStatusBarItem(string itemId)
    {
        var idx = _statusBarItems.FindIndex(i => string.Equals(i.Id, itemId, StringComparison.Ordinal));
        if (idx < 0)
        {
            return;
        }

        _statusBarItems[idx] = _statusBarItems[idx] with { IsVisible = !_statusBarItems[idx].IsVisible };
        PersistAndNotify();
    }

    public void ToggleJsonPreview()
    {
        IsJsonPreviewOpen = !IsJsonPreviewOpen;
        Changed?.Invoke(this, EventArgs.Empty);
    }

    public void ResetToDefault()
    {
        ActivePreset = WorkbenchLayoutPresets.Classic;
        SidebarMode = SidebarLayoutModes.Classic;
        ShowActivityBar = true;
        ShowPrimarySidebar = true;
        ShowSecondarySidebar = false;
        ShowStatusBar = false;
        ResetDefaultCollections();
        PersistAndNotify();
    }

    public string BuildLayoutJsonPreview()
    {
        var sb = new StringBuilder(256);
        sb.Append("{\n");
        sb.Append("  \"preset\": \"").Append(ActivePreset).Append("\",\n");
        sb.Append("  \"sidebarMode\": \"").Append(SidebarMode).Append("\",\n");
        sb.Append("  \"showActivityBar\": ").Append(ShowActivityBar ? "true" : "false").Append(",\n");
        sb.Append("  \"showPrimarySidebar\": ").Append(ShowPrimarySidebar ? "true" : "false").Append(",\n");
        sb.Append("  \"showSecondarySidebar\": ").Append(ShowSecondarySidebar ? "true" : "false").Append(",\n");
        sb.Append("  \"showStatusBar\": ").Append(ShowStatusBar ? "true" : "false").Append(",\n");
        sb.Append("  \"sections\": [");
        for (var i = 0; i < _sections.Count; i++)
        {
            if (i > 0)
            {
                sb.Append(", ");
            }

            sb.Append('"').Append(_sections[i].Id).Append('"');
        }

        sb.Append("]\n}");
        return sb.ToString();
    }

    private void LoadFromSettings()
    {
        var layout = _settings?.Current.Layout;
        if (layout is not null)
        {
            ActivePreset = string.IsNullOrWhiteSpace(layout.Preset) ? WorkbenchLayoutPresets.Classic : layout.Preset;
            SidebarMode = string.IsNullOrWhiteSpace(layout.SidebarMode) ? SidebarLayoutModes.Classic : layout.SidebarMode;
            ShowActivityBar = layout.ShowActivityBar;
            ShowPrimarySidebar = layout.ShowPrimarySidebar;
            ShowStatusBar = layout.ShowStatusBar;
        }

        ShowSecondarySidebar = _settings?.Current.RightPanel.IsOpen ?? false;
        ResetDefaultCollections();
    }

    private void ResetDefaultCollections()
    {
        var layout = _settings?.Current.Layout;
        var hiddenSections = layout?.HiddenSidebarSections ?? [];
        IReadOnlyList<string> order = layout?.SidebarSectionOrder is { Count: > 0 } saved ? saved : DefaultSectionOrder;

        _sections.Clear();
        foreach (var id in order)
        {
            var title = id switch
            {
                "projects" => "Projects",
                "recent" => "Recent",
                "bots" => "Bots",
                _ => id,
            };
            _sections.Add(new LayoutSectionItem(id, title, !hiddenSections.Contains(id)));
        }

        _projectMenuItems.Clear();
        var hiddenMenu = layout?.HiddenProjectMenuItems ?? [];
        _projectMenuItems.Add(new LayoutToggleItem("new-terminal", AppLangResources.Get(AppLangResourceKind.NewTerminal), !hiddenMenu.Contains("new-terminal")));
        _projectMenuItems.Add(new LayoutToggleItem("new-agent", AppLangResources.Get(AppLangResourceKind.NewAgent), !hiddenMenu.Contains("new-agent")));
        _projectMenuItems.Add(new LayoutToggleItem("open-file", AppLangResources.Get(AppLangResourceKind.OpenFile), !hiddenMenu.Contains("open-file")));

        _statusBarItems.Clear();
        var hiddenStatus = layout?.HiddenStatusBarItems ?? [];
        _statusBarItems.Add(new LayoutToggleItem("mode", "Mode", !hiddenStatus.Contains("mode")));
        _statusBarItems.Add(new LayoutToggleItem("settings", AppLangResources.Get(AppLangResourceKind.Settings), !hiddenStatus.Contains("settings")));
    }

    private void PersistAndNotify()
    {
        _settings?.Update(s =>
        {
            s.Layout.Preset = ActivePreset;
            s.Layout.SidebarMode = SidebarMode;
            s.Layout.ShowActivityBar = ShowActivityBar;
            s.Layout.ShowPrimarySidebar = ShowPrimarySidebar;
            s.Layout.ShowStatusBar = ShowStatusBar;
            s.Layout.SidebarSectionOrder = _sections.Select(static x => x.Id).ToList();
            s.Layout.HiddenSidebarSections = _sections.Where(static x => !x.IsVisible).Select(static x => x.Id).ToList();
            s.Layout.HiddenProjectMenuItems = _projectMenuItems.Where(static x => !x.IsVisible).Select(static x => x.Id).ToList();
            s.Layout.HiddenStatusBarItems = _statusBarItems.Where(static x => !x.IsVisible).Select(static x => x.Id).ToList();
            s.RightPanel.IsOpen = ShowSecondarySidebar;
        });

        Changed?.Invoke(this, EventArgs.Empty);
    }
}

/// <summary>
/// Workbench layout customizer panel (1:1 AwAUI counterpart of <c>LayoutCustomizerView</c>).
/// </summary>
public sealed class LayoutCustomizerPanel : Component
{
    public LayoutCustomizerState? State { get; set; }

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

        var header = new Div
        {
            Style = "display:flex;flex-direction:row;align-items:center;justify-content:space-between;padding:12px 14px;border-bottom:1px solid var(--arc-border-subtle);",
            Children =
            [
                new Div
                {
                    Style = "display:flex;flex-direction:row;align-items:center;gap:8px;",
                    Children =
                    [
                        new Svg(ArcIcons.SlidersHorizontal) { Style = "width:15px;height:15px;color:var(--arc-accent-strong);" },
                        new Text(isZh ? "自定义工作台布局" : "Customize Layout") { Style = "font-size:13.5px;font-weight:600;" },
                    ],
                },
                new Div
                {
                    Style = "display:flex;flex-direction:row;align-items:center;gap:6px;",
                    Children =
                    [
                        new ArcButton
                        {
                            Variant = ButtonVariant.Ghost,
                            Size = ControlSize.Small,
                            OnClick = _ => state.ResetToDefault(),
                            Children = [new Text(AppLangResources.Get(AppLangResourceKind.SettingsReset))],
                        },
                        new ArcButton
                        {
                            Variant = ButtonVariant.Ghost,
                            Size = ControlSize.Small,
                            OnClick = _ => state.Close(),
                            Children = [new Svg(ArcIcons.X) { Style = "width:14px;height:14px;" }],
                        },
                    ],
                },
            ],
        };

        var presetRow = new Div
        {
            Style = "display:flex;flex-direction:row;gap:6px;",
            Children =
            [
                BuildPresetButton(state, WorkbenchLayoutPresets.Classic, isZh ? "经典模式" : "Classic"),
                BuildPresetButton(state, WorkbenchLayoutPresets.Codex, "Codex"),
                BuildPresetButton(state, WorkbenchLayoutPresets.Focus, isZh ? "专注模式" : "Focus"),
            ],
        };

        var modeRow = new Div
        {
            Style = "display:flex;flex-direction:row;gap:6px;",
            Children =
            [
                BuildModeButton(state, SidebarLayoutModes.Classic, isZh ? "经典侧栏" : "Classic Sidebar"),
                BuildModeButton(state, SidebarLayoutModes.CodexTree, isZh ? "树形侧栏" : "Codex Tree"),
            ],
        };

        var slotToggles = new Div
        {
            Style = "display:flex;flex-direction:column;gap:4px;padding:8px;border-radius:8px;background-color:var(--arc-surface-muted);",
            Children =
            [
                BuildToggleRow(isZh ? "左侧项目图标轨" : "Activity Bar", state.ShowActivityBar, state.ToggleActivityBar, "slot-activity-bar"),
                BuildToggleRow(isZh ? "主侧边栏" : "Primary Sidebar", state.ShowPrimarySidebar, state.TogglePrimarySidebar, "slot-primary-sidebar"),
                BuildToggleRow(isZh ? "右侧辅助面板" : "Secondary Sidebar", state.ShowSecondarySidebar, state.ToggleSecondarySidebar, "slot-secondary-sidebar"),
                BuildToggleRow(isZh ? "底部状态栏" : "Status Bar", state.ShowStatusBar, state.ToggleStatusBar, "slot-status-bar"),
            ],
        };

        var sectionRows = new NodeList();
        for (var i = 0; i < state.Sections.Count; i++)
        {
            var sec = state.Sections[i];
            var canUp = i > 0;
            var canDown = i < state.Sections.Count - 1;
            sectionRows.Add(new Div
            {
                Style = "display:flex;flex-direction:row;align-items:center;justify-content:space-between;gap:4px;",
                Children =
                [
                    BuildToggleRow(sec.Title, sec.IsVisible, () => state.ToggleSectionVisibility(sec.Id), "section-" + sec.Id),
                    new Div
                    {
                        Style = "display:flex;flex-direction:row;gap:2px;",
                        Children =
                        [
                            new ArcButton
                            {
                                Variant = ButtonVariant.Ghost,
                                Size = ControlSize.Small,
                                Disabled = !canUp,
                                OnClick = _ => state.MoveSection(sec.Id, -1),
                                Children = [new Svg(ArcIcons.ArrowUp) { Style = "width:12px;height:12px;" }],
                            },
                            new ArcButton
                            {
                                Variant = ButtonVariant.Ghost,
                                Size = ControlSize.Small,
                                Disabled = !canDown,
                                OnClick = _ => state.MoveSection(sec.Id, 1),
                                Children = [new Svg(ArcIcons.ArrowDown) { Style = "width:12px;height:12px;" }],
                            },
                        ],
                    },
                ],
            });
        }

        var bodyChildren = new NodeList
        {
            new Text(isZh ? "布局预设" : "Presets") { Style = "font-size:11.5px;font-weight:600;color:var(--arc-text-muted);" },
            presetRow,
            new Text(isZh ? "侧边栏样式" : "Sidebar Style") { Style = "font-size:11.5px;font-weight:600;color:var(--arc-text-muted);margin-top:4px;" },
            modeRow,
            new Text(isZh ? "工作台槽位" : "Workbench Slots") { Style = "font-size:11.5px;font-weight:600;color:var(--arc-text-muted);margin-top:4px;" },
            slotToggles,
            new Text(isZh ? "侧边栏分区顺序" : "Sidebar Sections") { Style = "font-size:11.5px;font-weight:600;color:var(--arc-text-muted);margin-top:4px;" },
            new Div
            {
                Style = "display:flex;flex-direction:column;gap:4px;padding:8px;border-radius:8px;background-color:var(--arc-surface-muted);",
                Children = sectionRows,
            },
            new ArcButton
            {
                Variant = ButtonVariant.Ghost,
                Size = ControlSize.Small,
                OnClick = _ => state.ToggleJsonPreview(),
                Children =
                [
                    new Svg(ArcIcons.Code) { Style = "width:12px;height:12px;margin-right:6px;" },
                    new Text("layout.json"),
                ],
            },
        };

        if (state.IsJsonPreviewOpen)
        {
            bodyChildren.Add(new Div
            {
                Style = "padding:8px;border-radius:8px;background-color:var(--arc-surface-muted);border:1px solid var(--arc-border-subtle);",
                Children = [new Text(state.BuildLayoutJsonPreview()) { Style = "font-family:var(--arc-font-mono);font-size:11px;color:var(--arc-text-secondary);" }],
            });
        }

        var body = new ScrollArea
        {
            MaxHeight = "440px",
            Children =
            [
                new Div
                {
                    Style = "display:flex;flex-direction:column;gap:8px;padding:12px 14px;",
                    Children = bodyChildren,
                },
            ],
        };

        var card = new Div
        {
            Class = "octopus-modal-card",
            OnPointerDown = e => e.StopPropagation(),
            Children = [header, body],
        };
        card.Attributes["data-slot"] = "layout-customizer-card";

        var scrim = new Div
        {
            Class = "octopus-modal-scrim centered",
            OnPointerDown = _ => state.Close(),
            Children = [card],
        };
        scrim.Attributes["data-slot"] = "layout-customizer";
        return scrim;
    }

    private static ArcButton BuildPresetButton(LayoutCustomizerState state, string preset, string label)
    {
        var active = string.Equals(state.ActivePreset, preset, StringComparison.OrdinalIgnoreCase);
        return new ArcButton
        {
            Variant = active ? ButtonVariant.Primary : ButtonVariant.Secondary,
            Size = ControlSize.Small,
            OnClick = _ => state.ApplyPreset(preset),
            Rest = new AttributeDictionary { ["data-layout-preset"] = preset },
            Children = [new Text(label)],
        };
    }

    private static ArcButton BuildModeButton(LayoutCustomizerState state, string mode, string label)
    {
        var active = string.Equals(state.SidebarMode, mode, StringComparison.OrdinalIgnoreCase);
        return new ArcButton
        {
            Variant = active ? ButtonVariant.Primary : ButtonVariant.Secondary,
            Size = ControlSize.Small,
            OnClick = _ => state.SetSidebarMode(mode),
            Rest = new AttributeDictionary { ["data-sidebar-mode"] = mode },
            Children = [new Text(label)],
        };
    }

    private static Div BuildToggleRow(string label, bool isChecked, Action onToggle, string slot)
    {
        var row = new Div
        {
            Class = "octopus-row",
            Style = "padding:5px 8px;gap:8px;flex:1;",
            OnClick = _ => onToggle(),
            Children =
            [
                new Svg(isChecked ? ArcIcons.CircleCheck : ArcIcons.Circle)
                {
                    Style = isChecked
                        ? "width:14px;height:14px;color:var(--arc-accent-strong);"
                        : "width:14px;height:14px;color:var(--arc-text-muted);",
                },
                new Text(label) { Style = "font-size:12px;color:var(--arc-foreground);" },
            ],
        };
        row.Attributes["data-toggle"] = slot;
        return row;
    }

    protected override bool PropsEqual(Component other) =>
        other is LayoutCustomizerPanel o && ReferenceEquals(o.State, State);

    protected override void AdoptProps(Component other)
    {
        var o = (LayoutCustomizerPanel)other;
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
