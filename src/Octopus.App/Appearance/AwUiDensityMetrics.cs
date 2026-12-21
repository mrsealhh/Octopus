using System.Globalization;
using AwA.Arc;
using AwA.Arc.Themes.Corners;
using Octopus.Core.Settings;

namespace Octopus.App.Appearance;

/// <summary>
/// Structural dimensions and spacing for each desktop layout style (<see cref="UiDensityValues.Compact"/> vs
/// <see cref="UiDensityValues.Comfortable"/>). Mirrors <c>Octopus.App.Appearance.UiDensityMetrics</c> 1:1 and
/// projects both Arc CSS tokens (<c>--arc-*</c>) and Octopus layout CSS custom properties (<c>--octopus-*</c>).
/// </summary>
public sealed record AwUiDensityMetrics
{
    public const string PresetSlot = "octopus.density";

    public required string Key { get; init; }
    public required double CornerScale { get; init; }

    // ---- Shell & top bar ----
    public required double TopRowHeight { get; init; }
    public required double IconButtonSize { get; init; }
    public required double TopIconSize { get; init; }
    public required double LogoSize { get; init; }
    public required double SplitterWidth { get; init; }
    public required double DockGap { get; init; }
    public required double TabMaxWidth { get; init; }

    // ---- Project rail ----
    public required double ProjectRailWidth { get; init; }
    public required double ProjectSlotSize { get; init; }
    public required double ProjectChipSize { get; init; }
    public required double ProjectChipPixelSize { get; init; }
    public required double ProjectChipIconSize { get; init; }
    public required double GroupPreviewSize { get; init; }
    public required double GroupCapsuleWidth { get; init; }
    public required double GroupHeaderHeight { get; init; }
    public required double RailSpacing { get; init; }
    public required CssThickness RailMargin { get; init; }
    public required CssThickness RailBottomMargin { get; init; }
    public required double StatusBadgeSize { get; init; }
    public required double StatusBadgeCorner { get; init; }

    // ---- Left project panel & items ----
    public required CssThickness PanelGroupMargin { get; init; }
    public required CssThickness PanelNameMargin { get; init; }
    public required double PanelNameHeight { get; init; }
    public required CssThickness PanelNamePadding { get; init; }
    public required double PanelNameActionSize { get; init; }
    public required CssThickness PanelPathMargin { get; init; }
    public required CssThickness PanelSearchMargin { get; init; }
    public required CssThickness PanelListMargin { get; init; }
    public required CssThickness PanelHeaderMargin { get; init; }
    public required double ItemRowHeight { get; init; }
    public required CssThickness ItemRowMargin { get; init; }
    public required double ItemAgentIconSize { get; init; }
    public required double ItemIconSize { get; init; }
    public required CssThickness ItemAgentIconMargin { get; init; }
    public required CssThickness ItemIconMargin { get; init; }
    public required CssThickness SubagentListMargin { get; init; }
    public required double SubagentListSpacing { get; init; }
    public required CssThickness SubagentCardPadding { get; init; }
    public required double SubagentFoldHeight { get; init; }

    // ---- Right explorer panel ----
    public required double ExplorerHeaderHeight { get; init; }
    public required CssThickness ExplorerHeaderMargin { get; init; }
    public required CssThickness ExplorerSearchMargin { get; init; }
    public required double ExplorerSearchSpacing { get; init; }
    public required double FileTreeRowHeight { get; init; }
    public required double FileTreeIconSize { get; init; }
    public required CssThickness FileTreeIconMargin { get; init; }
    public required CssThickness GitCommitMargin { get; init; }
    public required double GitCommitSpacing { get; init; }
    public required double GitTextareaHeight { get; init; }
    public required double GitGroupHeight { get; init; }
    public required double GitRowHeight { get; init; }
    public required double GitActionSize { get; init; }
    public required CssThickness GitCommitInnerMargin { get; init; }
    public required double GitCommitFileHeight { get; init; }
    public required double SearchRowHeight { get; init; }
    public required double SearchMatchHeight { get; init; }
    public required CssThickness SessionAgentMargin { get; init; }
    public required CssThickness SessionRowPadding { get; init; }
    public required CssThickness TunnelRowPadding { get; init; }

    // ---- File header & launcher ----
    public required double FileHeaderHeight { get; init; }
    public required double LauncherFirstWidth { get; init; }
    public required double LauncherSubWidth { get; init; }
    public required double LauncherRowHeight { get; init; }
    public required double LauncherModelRowHeight { get; init; }
    public required CssThickness LauncherSectionMargin { get; init; }
    public required double LauncherSectionSpacing { get; init; }
    public required CssThickness LauncherFooterMargin { get; init; }

    // ---- Settings pages ----
    public required double SettingsNavWidth { get; init; }
    public required double SettingsContentMaxWidth { get; init; }
    public required CssThickness SettingsContentMargin { get; init; }
    public required double SettingsPageSpacing { get; init; }
    public required CssThickness SettingsCardPadding { get; init; }
    public required CssThickness SettingsRowPadding { get; init; }
    public required CssThickness SettingsAgentHeaderMargin { get; init; }
    public required CssThickness SettingsAgentDetailMargin { get; init; }
    public required double SettingsAgentDetailSpacing { get; init; }
    public required double SettingsFieldSpacing { get; init; }
    public required CssThickness SettingsSurfaceCardPadding { get; init; }
    public required double SettingsSurfacePreviewHeight { get; init; }

    // ---- Agent GUI (ACP) ----
    public required double AgentGuiHeaderHeight { get; init; }
    public required CssThickness AgentGuiStreamMargin { get; init; }
    public required double AgentGuiTurnSpacing { get; init; }
    public required CssThickness AgentGuiComposerMargin { get; init; }
    public required CssThickness AgentGuiComposerPadding { get; init; }
    public required double AgentGuiComposerMinHeight { get; init; }
    public required double AgentGuiComposerLineHeight { get; init; }
    public required double AgentGuiComposerSectionSpacing { get; init; }
    public required double AgentGuiComposerToolbarItemSpacing { get; init; }
    public required double AgentGuiComposerToolbarLineSpacing { get; init; }
    public required double AgentGuiComposerToolbarColumnSpacing { get; init; }
    public required double AgentGuiComposerControlHeight { get; init; }
    public required double AgentGuiComposerCapsuleInnerHeight { get; init; }
    public required double AgentGuiComposerSendButtonSize { get; init; }
    public required CssThickness AgentGuiComposerFooterMargin { get; init; }

    // ---- Arc design & control tokens ----
    public required double ControlSizeSM { get; init; }
    public required double ControlSizeMD { get; init; }
    public required double ControlSizeLG { get; init; }
    public required double TypeXS { get; init; }
    public required double TypeSM { get; init; }
    public required double TypeBase { get; init; }
    public required double TypeLG { get; init; }
    public required double TypeXL { get; init; }
    public required double DockActionSize { get; init; }
    public required double DockActionGlyphSize { get; init; }
    public required double DockTabHeight { get; init; }
    public required CssThickness DockTabInlinePadding { get; init; }
    public required double DockTabFontSize { get; init; }
    public required double DockTabIconSize { get; init; }
    public required double DockTabItemGap { get; init; }
    public required double DockTabGap { get; init; }
    public required double TreeIndentWidth { get; init; }
    public required double TreeRowInlinePadding { get; init; }
    public required double TreeContentGap { get; init; }
    public required double TreeRowGap { get; init; }
    public required CssThickness TreePadding { get; init; }
    public required CssThickness SegmentedTrackInset { get; init; }
    public required CssThickness SegmentedSegmentInset { get; init; }
    public required double SegmentedSegmentGap { get; init; }
    public required CssThickness ToggleGroupPadding { get; init; }
    public required double ToggleItemSizeSM { get; init; }
    public required CssThickness ToggleItemInsetSM { get; init; }
    public required double ToggleIconSizeSM { get; init; }
    public required double ToggleIconGap { get; init; }
    public required double ButtonInlinePaddingSM { get; init; }
    public required double ButtonInlinePaddingMD { get; init; }
    public required double SelectOptionHeight { get; init; }
    public required CssThickness SelectTriggerPadding { get; init; }
    public required double SearchIconSize { get; init; }
    public required double SearchClearSlotSize { get; init; }
    public required double SearchClearIconSize { get; init; }
    public required double InlineEditSlotMinHeight { get; init; }
    public required double InlineEditActionSize { get; init; }
    public required CssThickness InlineEditLinePadding { get; init; }
    public required CssThickness InlineEditBodyPadding { get; init; }
    public required CssThickness InlineEditBodyEditingPadding { get; init; }
    public required CssThickness SettingsRowInset { get; init; }
    public required double SettingsRowTextGap { get; init; }
    public required CssThickness SettingsRowControlMargin { get; init; }
    public required CssThickness SettingsGroupRowsInset { get; init; }
    public required double SidebarRowHeight { get; init; }
    public required double SidebarNestedRowHeight { get; init; }
    public required double SidebarRowFontSize { get; init; }
    public required double SidebarRowGlyphSize { get; init; }
    public required double SidebarSectionGap { get; init; }
    public required double SidebarSectionHeaderHeight { get; init; }
    public required CssThickness SidebarPanePadding { get; init; }
    public required CssThickness PopoverPanelPadding { get; init; }
    public required CssThickness TextareaFramePadding { get; init; }

    /// <summary>Compact layout style: higher information density, tighter margins and rows (system default).</summary>
    public static AwUiDensityMetrics Compact { get; } = new()
    {
        Key = UiDensityValues.Compact,
        CornerScale = 0.32,

        TopRowHeight = 34,
        IconButtonSize = 24,
        TopIconSize = 14,
        LogoSize = 17,
        SplitterWidth = 3,
        DockGap = 2,
        TabMaxWidth = 168,

        ProjectRailWidth = 46,
        ProjectSlotSize = 36,
        ProjectChipSize = 28,
        ProjectChipPixelSize = 20,
        ProjectChipIconSize = 14,
        GroupPreviewSize = 20,
        GroupCapsuleWidth = 40,
        GroupHeaderHeight = 22,
        RailSpacing = 2,
        RailMargin = new(0, 6, 0, 4),
        RailBottomMargin = new(0, 0, 0, 6),
        StatusBadgeSize = 14,
        StatusBadgeCorner = 7,

        PanelGroupMargin = new(11, 5, 10, -2),
        PanelNameMargin = new(6, 5, 6, 1),
        PanelNameHeight = 26,
        PanelNamePadding = new(4, 0, 3, 0),
        PanelNameActionSize = 20,
        PanelPathMargin = new(11, 1, 10, 5),
        PanelSearchMargin = new(6, 0, 6, 4),
        PanelListMargin = new(4, 0, 4, 6),
        PanelHeaderMargin = new(6, 2, 0, 0),
        ItemRowHeight = 24,
        ItemRowMargin = new(6, 0, 6, 0),
        ItemAgentIconSize = 15,
        ItemIconSize = 14,
        ItemAgentIconMargin = new(0, 0, 6, 0),
        ItemIconMargin = new(1, 0, 7, 0),
        SubagentListMargin = new(14, 1, 2, 2),
        SubagentListSpacing = 2,
        SubagentCardPadding = new(6, 3, 6, 4),
        SubagentFoldHeight = 20,

        ExplorerHeaderHeight = 26,
        ExplorerHeaderMargin = new(10, 0, 6, 1),
        ExplorerSearchMargin = new(8, 1, 8, 4),
        ExplorerSearchSpacing = 4,
        FileTreeRowHeight = 23,
        FileTreeIconSize = 14,
        FileTreeIconMargin = new(0, 0, 6, 0),
        GitCommitMargin = new(8, 1, 8, 4),
        GitCommitSpacing = 4,
        GitTextareaHeight = 42,
        GitGroupHeight = 23,
        GitRowHeight = 22,
        GitActionSize = 20,
        GitCommitInnerMargin = new(4, 3, 6, 3),
        GitCommitFileHeight = 21,
        SearchRowHeight = 22,
        SearchMatchHeight = 20,
        SessionAgentMargin = new(7, 4),
        SessionRowPadding = new(8, 4, 6, 4),
        TunnelRowPadding = new(8, 4, 6, 4),

        FileHeaderHeight = 26,
        LauncherFirstWidth = 216,
        LauncherSubWidth = 312,
        LauncherRowHeight = 26,
        LauncherModelRowHeight = 24,
        LauncherSectionMargin = new(10, 6, 10, 0),
        LauncherSectionSpacing = 7,
        LauncherFooterMargin = new(10, 8, 10, 8),

        SettingsNavWidth = 196,
        SettingsContentMaxWidth = 920,
        SettingsContentMargin = new(24, 18, 24, 40),
        SettingsPageSpacing = 10,
        SettingsCardPadding = new(12, 7),
        SettingsRowPadding = new(12, 6),
        SettingsAgentHeaderMargin = new(4, 3, 8, 3),
        SettingsAgentDetailMargin = new(44, 2, 12, 10),
        SettingsAgentDetailSpacing = 7,
        SettingsFieldSpacing = 6,
        SettingsSurfaceCardPadding = new(10, 9),
        SettingsSurfacePreviewHeight = 82,

        AgentGuiHeaderHeight = 28,
        AgentGuiStreamMargin = new(12, 8, 12, 10),
        AgentGuiTurnSpacing = 5,
        AgentGuiComposerMargin = new(12, 4, 12, 8),
        AgentGuiComposerPadding = new(10, 8, 10, 8),
        AgentGuiComposerMinHeight = 32,
        AgentGuiComposerLineHeight = 20,
        AgentGuiComposerSectionSpacing = 6,
        AgentGuiComposerToolbarItemSpacing = 4,
        AgentGuiComposerToolbarLineSpacing = 6,
        AgentGuiComposerToolbarColumnSpacing = 8,
        AgentGuiComposerControlHeight = 26,
        AgentGuiComposerCapsuleInnerHeight = 20,
        AgentGuiComposerSendButtonSize = 28,
        AgentGuiComposerFooterMargin = new(4, 6, 4, 0),

        ControlSizeSM = 28,
        ControlSizeMD = 32,
        ControlSizeLG = 38,
        TypeXS = 11,
        TypeSM = 12,
        TypeBase = 13,
        TypeLG = 15,
        TypeXL = 18,
        DockActionSize = 22,
        DockActionGlyphSize = 13,
        DockTabHeight = 26,
        DockTabInlinePadding = new(7, 0),
        DockTabFontSize = 12,
        DockTabIconSize = 13,
        DockTabItemGap = 5,
        DockTabGap = 1,
        TreeIndentWidth = 12,
        TreeRowInlinePadding = 5,
        TreeContentGap = 4,
        TreeRowGap = 1,
        TreePadding = new(2),
        SegmentedTrackInset = new(2),
        SegmentedSegmentInset = new(8, 3),
        SegmentedSegmentGap = 2,
        ToggleGroupPadding = new(2),
        ToggleItemSizeSM = 24,
        ToggleItemInsetSM = new(6, 0),
        ToggleIconSizeSM = 14,
        ToggleIconGap = 4,
        ButtonInlinePaddingSM = 9,
        ButtonInlinePaddingMD = 12,
        SelectOptionHeight = 28,
        SelectTriggerPadding = new(9, 0),
        SearchIconSize = 14,
        SearchClearSlotSize = 20,
        SearchClearIconSize = 13,
        InlineEditSlotMinHeight = 24,
        InlineEditActionSize = 22,
        InlineEditLinePadding = new(0, 0, 54, 0),
        InlineEditBodyPadding = new(6, 2),
        InlineEditBodyEditingPadding = new(6, 2, 20, 2),
        SettingsRowInset = new(0, 9),
        SettingsRowTextGap = 2,
        SettingsRowControlMargin = new(12, 0, 0, 0),
        SettingsGroupRowsInset = new(12, 0),
        SidebarRowHeight = 27,
        SidebarNestedRowHeight = 25,
        SidebarRowFontSize = 12,
        SidebarRowGlyphSize = 14,
        SidebarSectionGap = 10,
        SidebarSectionHeaderHeight = 22,
        SidebarPanePadding = new(8),
        PopoverPanelPadding = new(4),
        TextareaFramePadding = new(8, 6),
    };

    /// <summary>Comfortable layout style: generous breathing room and taller touch/click surfaces.</summary>
    public static AwUiDensityMetrics Comfortable { get; } = new()
    {
        Key = UiDensityValues.Comfortable,
        CornerScale = 0.45,

        TopRowHeight = 40,
        IconButtonSize = 28,
        TopIconSize = 16,
        LogoSize = 20,
        SplitterWidth = 4,
        DockGap = 4,
        TabMaxWidth = 200,

        ProjectRailWidth = 54,
        ProjectSlotSize = 42,
        ProjectChipSize = 34,
        ProjectChipPixelSize = 24,
        ProjectChipIconSize = 16,
        GroupPreviewSize = 24,
        GroupCapsuleWidth = 46,
        GroupHeaderHeight = 26,
        RailSpacing = 4,
        RailMargin = new(0, 10, 0, 6),
        RailBottomMargin = new(0, 0, 0, 10),
        StatusBadgeSize = 16,
        StatusBadgeCorner = 8,

        PanelGroupMargin = new(16, 10, 14, -4),
        PanelNameMargin = new(10, 9, 10, 2),
        PanelNameHeight = 30,
        PanelNamePadding = new(5, 0, 4, 0),
        PanelNameActionSize = 22,
        PanelPathMargin = new(16, 1, 14, 8),
        PanelSearchMargin = new(10, 0, 10, 6),
        PanelListMargin = new(6, 0, 6, 8),
        PanelHeaderMargin = new(8, 6, 0, 0),
        ItemRowHeight = 30,
        ItemRowMargin = new(8, 0, 8, 0),
        ItemAgentIconSize = 18,
        ItemIconSize = 16,
        ItemAgentIconMargin = new(0, 0, 8, 0),
        ItemIconMargin = new(1, 0, 9, 0),
        SubagentListMargin = new(18, 1, 2, 4),
        SubagentListSpacing = 3,
        SubagentCardPadding = new(7, 5, 7, 6),
        SubagentFoldHeight = 24,

        ExplorerHeaderHeight = 32,
        ExplorerHeaderMargin = new(14, 0, 8, 2),
        ExplorerSearchMargin = new(10, 2, 10, 6),
        ExplorerSearchSpacing = 6,
        FileTreeRowHeight = 30,
        FileTreeIconSize = 16,
        FileTreeIconMargin = new(0, 0, 8, 0),
        GitCommitMargin = new(10, 2, 10, 6),
        GitCommitSpacing = 6,
        GitTextareaHeight = 52,
        GitGroupHeight = 30,
        GitRowHeight = 28,
        GitActionSize = 22,
        GitCommitInnerMargin = new(4, 5, 8, 5),
        GitCommitFileHeight = 26,
        SearchRowHeight = 28,
        SearchMatchHeight = 24,
        SessionAgentMargin = new(9, 7),
        SessionRowPadding = new(10, 6, 6, 7),
        TunnelRowPadding = new(10, 6, 6, 6),

        FileHeaderHeight = 32,
        LauncherFirstWidth = 232,
        LauncherSubWidth = 332,
        LauncherRowHeight = 32,
        LauncherModelRowHeight = 30,
        LauncherSectionMargin = new(12, 10, 12, 0),
        LauncherSectionSpacing = 10,
        LauncherFooterMargin = new(12, 10, 12, 10),

        SettingsNavWidth = 230,
        SettingsContentMaxWidth = 820,
        SettingsContentMargin = new(34, 26, 34, 60),
        SettingsPageSpacing = 16,
        SettingsCardPadding = new(14, 10),
        SettingsRowPadding = new(14, 8),
        SettingsAgentHeaderMargin = new(6, 6, 10, 6),
        SettingsAgentDetailMargin = new(52, 2, 16, 16),
        SettingsAgentDetailSpacing = 12,
        SettingsFieldSpacing = 10,
        SettingsSurfaceCardPadding = new(13, 12),
        SettingsSurfacePreviewHeight = 104,

        AgentGuiHeaderHeight = 34,
        AgentGuiStreamMargin = new(18, 12, 18, 16),
        AgentGuiTurnSpacing = 8,
        AgentGuiComposerMargin = new(18, 6, 18, 12),
        AgentGuiComposerPadding = new(12, 10, 12, 10),
        AgentGuiComposerMinHeight = 40,
        AgentGuiComposerLineHeight = 22,
        AgentGuiComposerSectionSpacing = 8,
        AgentGuiComposerToolbarItemSpacing = 6,
        AgentGuiComposerToolbarLineSpacing = 6,
        AgentGuiComposerToolbarColumnSpacing = 10,
        AgentGuiComposerControlHeight = 30,
        AgentGuiComposerCapsuleInnerHeight = 24,
        AgentGuiComposerSendButtonSize = 32,
        AgentGuiComposerFooterMargin = new(4, 6, 4, 0),

        ControlSizeSM = 36,
        ControlSizeMD = 40,
        ControlSizeLG = 46,
        TypeXS = 12,
        TypeSM = 14,
        TypeBase = 15,
        TypeLG = 18,
        TypeXL = 22,
        DockActionSize = 24,
        DockActionGlyphSize = 14,
        DockTabHeight = 28,
        DockTabInlinePadding = new(10, 0),
        DockTabFontSize = 13,
        DockTabIconSize = 14,
        DockTabItemGap = 6,
        DockTabGap = 2,
        TreeIndentWidth = 16,
        TreeRowInlinePadding = 8,
        TreeContentGap = 6,
        TreeRowGap = 2,
        TreePadding = new(4),
        SegmentedTrackInset = new(3),
        SegmentedSegmentInset = new(12, 6),
        SegmentedSegmentGap = 3,
        ToggleGroupPadding = new(3),
        ToggleItemSizeSM = 28,
        ToggleItemInsetSM = new(8, 0),
        ToggleIconSizeSM = 15,
        ToggleIconGap = 5,
        ButtonInlinePaddingSM = 12,
        ButtonInlinePaddingMD = 16,
        SelectOptionHeight = 34,
        SelectTriggerPadding = new(12, 0),
        SearchIconSize = 16,
        SearchClearSlotSize = 24,
        SearchClearIconSize = 15,
        InlineEditSlotMinHeight = 30,
        InlineEditActionSize = 26,
        InlineEditLinePadding = new(0, 0, 62, 0),
        InlineEditBodyPadding = new(8, 4),
        InlineEditBodyEditingPadding = new(8, 4, 24, 4),
        SettingsRowInset = new(0, 16),
        SettingsRowTextGap = 4,
        SettingsRowControlMargin = new(16, 0, 0, 0),
        SettingsGroupRowsInset = new(16, 0),
        SidebarRowHeight = 32,
        SidebarNestedRowHeight = 30,
        SidebarRowFontSize = 14,
        SidebarRowGlyphSize = 16,
        SidebarSectionGap = 16,
        SidebarSectionHeaderHeight = 26,
        SidebarPanePadding = new(12),
        PopoverPanelPadding = new(8),
        TextareaFramePadding = new(10, 8),
    };

    public static AwUiDensityMetrics For(string? density) =>
        string.Equals(density, UiDensityValues.Comfortable, StringComparison.OrdinalIgnoreCase)
            ? Comfortable
            : Compact;

    public static string Normalize(string? density) =>
        string.Equals(density, UiDensityValues.Comfortable, StringComparison.OrdinalIgnoreCase)
            ? UiDensityValues.Comfortable
            : UiDensityValues.Compact;

    /// <summary>Applies this style's Arc density and corner scale to <paramref name="theme"/>.</summary>
    public void ApplyToArc(ArcThemeBuilder theme, double? explicitCornerScale = null)
    {
        ArgumentNullException.ThrowIfNull(theme);
        var isCompact = string.Equals(Key, UiDensityValues.Compact, StringComparison.Ordinal);
        theme.Density(isCompact ? ArcDensity.Compact : ArcDensity.Comfortable)
            .Corners(ArcCornerStyle.Scale(explicitCornerScale ?? CornerScale));
    }

    /// <summary>Writes all Arc control/type density tokens and Octopus structural metrics as CSS custom properties.</summary>
    public void WriteCssVariables(IDictionary<string, string> target)
    {
        ArgumentNullException.ThrowIfNull(target);

        // Arc core overrides matching Octopus desktop density (overrides ArcDesignTokens defaults).
        target["--arc-control-sm"] = Px(ControlSizeSM);
        target["--arc-control-md"] = Px(ControlSizeMD);
        target["--arc-control-lg"] = Px(ControlSizeLG);
        target["--arc-type-xs"] = Px(TypeXS);
        target["--arc-type-sm"] = Px(TypeSM);
        target["--arc-type-base"] = Px(TypeBase);
        target["--arc-type-lg"] = Px(TypeLG);
        target["--arc-type-xl"] = Px(TypeXL);
        target["--arc-btn-px-sm"] = Px(ButtonInlinePaddingSM);
        target["--arc-btn-px-md"] = Px(ButtonInlinePaddingMD);

        // Arc component-specific tokens mirrored from TKCode.Arc preset tokens.
        target["--arc-dock-layout-padding"] = "0px";
        target["--arc-dock-layout-gap"] = Px(DockGap);
        target["--arc-dock-strip-height"] = Px(TopRowHeight);
        target["--arc-dock-action-size"] = Px(DockActionSize);
        target["--arc-dock-action-glyph-size"] = Px(DockActionGlyphSize);
        target["--arc-dock-tab-height"] = Px(DockTabHeight);
        target["--arc-dock-tab-inline-padding"] = DockTabInlinePadding.ToCss();
        target["--arc-dock-tab-font-size"] = Px(DockTabFontSize);
        target["--arc-dock-tab-icon-size"] = Px(DockTabIconSize);
        target["--arc-dock-tab-item-gap"] = Px(DockTabItemGap);
        target["--arc-dock-tab-gap"] = Px(DockTabGap);
        target["--arc-popover-panel-max-width"] = "640px";
        target["--arc-popover-panel-padding"] = PopoverPanelPadding.ToCss();
        target["--arc-menu-context-max-height"] = "none";
        target["--arc-tree-indent-width"] = Px(TreeIndentWidth);
        target["--arc-tree-row-inline-padding"] = Px(TreeRowInlinePadding);
        target["--arc-tree-content-gap"] = Px(TreeContentGap);
        target["--arc-tree-row-gap"] = Px(TreeRowGap);
        target["--arc-tree-padding"] = TreePadding.ToCss();
        target["--arc-segmented-track-inset"] = SegmentedTrackInset.ToCss();
        target["--arc-segmented-segment-inset"] = SegmentedSegmentInset.ToCss();
        target["--arc-segmented-segment-gap"] = Px(SegmentedSegmentGap);
        target["--arc-toggle-group-padding"] = ToggleGroupPadding.ToCss();
        target["--arc-toggle-item-size-sm"] = Px(ToggleItemSizeSM);
        target["--arc-toggle-item-inset-sm"] = ToggleItemInsetSM.ToCss();
        target["--arc-toggle-icon-size-sm"] = Px(ToggleIconSizeSM);
        target["--arc-toggle-icon-gap"] = Px(ToggleIconGap);
        target["--arc-select-option-height"] = Px(SelectOptionHeight);
        target["--arc-select-trigger-padding"] = SelectTriggerPadding.ToCss();
        target["--arc-search-icon-size"] = Px(SearchIconSize);
        target["--arc-search-clear-slot-size"] = Px(SearchClearSlotSize);
        target["--arc-search-clear-icon-size"] = Px(SearchClearIconSize);
        target["--arc-inline-edit-slot-min-height"] = Px(InlineEditSlotMinHeight);
        target["--arc-inline-edit-action-size"] = Px(InlineEditActionSize);
        target["--arc-inline-edit-line-padding"] = InlineEditLinePadding.ToCss();
        target["--arc-inline-edit-body-padding"] = InlineEditBodyPadding.ToCss();
        target["--arc-inline-edit-body-editing-padding"] = InlineEditBodyEditingPadding.ToCss();
        target["--arc-settings-row-inset"] = SettingsRowInset.ToCss();
        target["--arc-settings-row-text-gap"] = Px(SettingsRowTextGap);
        target["--arc-settings-row-control-margin"] = SettingsRowControlMargin.ToCss();
        target["--arc-settings-group-rows-inset"] = SettingsGroupRowsInset.ToCss();
        target["--arc-sidebar-expanded-width"] = Px(SettingsNavWidth);
        target["--arc-sidebar-row-height"] = Px(SidebarRowHeight);
        target["--arc-sidebar-nested-row-height"] = Px(SidebarNestedRowHeight);
        target["--arc-sidebar-row-font-size"] = Px(SidebarRowFontSize);
        target["--arc-sidebar-row-glyph-size"] = Px(SidebarRowGlyphSize);
        target["--arc-sidebar-section-gap"] = Px(SidebarSectionGap);
        target["--arc-sidebar-section-header-height"] = Px(SidebarSectionHeaderHeight);
        target["--arc-sidebar-pane-padding"] = SidebarPanePadding.ToCss();
        target["--arc-textarea-frame-padding"] = TextareaFramePadding.ToCss();

        // Octopus structural metrics (1:1 with Octopus* dynamic resources).
        target["--octopus-top-row-height"] = Px(TopRowHeight);
        target["--octopus-icon-button-size"] = Px(IconButtonSize);
        target["--octopus-top-icon-size"] = Px(TopIconSize);
        target["--octopus-logo-size"] = Px(LogoSize);
        target["--octopus-splitter-width"] = Px(SplitterWidth);
        target["--octopus-dock-gap"] = Px(DockGap);
        target["--octopus-tab-max-width"] = Px(TabMaxWidth);

        target["--octopus-rail-width"] = Px(ProjectRailWidth);
        target["--octopus-project-slot-size"] = Px(ProjectSlotSize);
        target["--octopus-project-chip-size"] = Px(ProjectChipSize);
        target["--octopus-project-chip-pixel-size"] = Px(ProjectChipPixelSize);
        target["--octopus-project-chip-icon-size"] = Px(ProjectChipIconSize);
        target["--octopus-group-preview-size"] = Px(GroupPreviewSize);
        target["--octopus-group-capsule-width"] = Px(GroupCapsuleWidth);
        target["--octopus-group-header-height"] = Px(GroupHeaderHeight);
        target["--octopus-rail-spacing"] = Px(RailSpacing);
        target["--octopus-rail-margin"] = RailMargin.ToCss();
        target["--octopus-rail-bottom-margin"] = RailBottomMargin.ToCss();
        target["--octopus-status-badge-size"] = Px(StatusBadgeSize);
        target["--octopus-status-badge-corner"] = Px(StatusBadgeCorner);

        target["--octopus-panel-group-margin"] = PanelGroupMargin.ToCss();
        target["--octopus-panel-name-margin"] = PanelNameMargin.ToCss();
        target["--octopus-panel-name-height"] = Px(PanelNameHeight);
        target["--octopus-panel-name-padding"] = PanelNamePadding.ToCss();
        target["--octopus-panel-name-action-size"] = Px(PanelNameActionSize);
        target["--octopus-panel-path-margin"] = PanelPathMargin.ToCss();
        target["--octopus-panel-search-margin"] = PanelSearchMargin.ToCss();
        target["--octopus-panel-list-margin"] = PanelListMargin.ToCss();
        target["--octopus-panel-header-margin"] = PanelHeaderMargin.ToCss();
        target["--octopus-item-row-height"] = Px(ItemRowHeight);
        target["--octopus-item-row-margin"] = ItemRowMargin.ToCss();
        target["--octopus-item-agent-icon-size"] = Px(ItemAgentIconSize);
        target["--octopus-item-icon-size"] = Px(ItemIconSize);
        target["--octopus-item-agent-icon-margin"] = ItemAgentIconMargin.ToCss();
        target["--octopus-item-icon-margin"] = ItemIconMargin.ToCss();
        target["--octopus-subagent-list-margin"] = SubagentListMargin.ToCss();
        target["--octopus-subagent-list-spacing"] = Px(SubagentListSpacing);
        target["--octopus-subagent-card-padding"] = SubagentCardPadding.ToCss();
        target["--octopus-subagent-fold-height"] = Px(SubagentFoldHeight);

        target["--octopus-explorer-header-height"] = Px(ExplorerHeaderHeight);
        target["--octopus-explorer-header-margin"] = ExplorerHeaderMargin.ToCss();
        target["--octopus-explorer-search-margin"] = ExplorerSearchMargin.ToCss();
        target["--octopus-explorer-search-spacing"] = Px(ExplorerSearchSpacing);
        target["--octopus-file-tree-row-height"] = Px(FileTreeRowHeight);
        target["--octopus-file-tree-icon-size"] = Px(FileTreeIconSize);
        target["--octopus-file-tree-icon-margin"] = FileTreeIconMargin.ToCss();
        target["--octopus-git-commit-margin"] = GitCommitMargin.ToCss();
        target["--octopus-git-commit-spacing"] = Px(GitCommitSpacing);
        target["--octopus-git-textarea-height"] = Px(GitTextareaHeight);
        target["--octopus-git-group-height"] = Px(GitGroupHeight);
        target["--octopus-git-row-height"] = Px(GitRowHeight);
        target["--octopus-git-action-size"] = Px(GitActionSize);
        target["--octopus-git-commit-inner-margin"] = GitCommitInnerMargin.ToCss();
        target["--octopus-git-commit-file-height"] = Px(GitCommitFileHeight);
        target["--octopus-search-row-height"] = Px(SearchRowHeight);
        target["--octopus-search-match-height"] = Px(SearchMatchHeight);
        target["--octopus-session-agent-margin"] = SessionAgentMargin.ToCss();
        target["--octopus-session-row-padding"] = SessionRowPadding.ToCss();
        target["--octopus-tunnel-row-padding"] = TunnelRowPadding.ToCss();

        target["--octopus-file-header-height"] = Px(FileHeaderHeight);
        target["--octopus-launcher-first-width"] = Px(LauncherFirstWidth);
        target["--octopus-launcher-sub-width"] = Px(LauncherSubWidth);
        target["--octopus-launcher-row-height"] = Px(LauncherRowHeight);
        target["--octopus-launcher-model-row-height"] = Px(LauncherModelRowHeight);
        target["--octopus-launcher-section-margin"] = LauncherSectionMargin.ToCss();
        target["--octopus-launcher-section-spacing"] = Px(LauncherSectionSpacing);
        target["--octopus-launcher-footer-margin"] = LauncherFooterMargin.ToCss();

        target["--octopus-settings-nav-width"] = Px(SettingsNavWidth);
        target["--octopus-settings-content-max-width"] = Px(SettingsContentMaxWidth);
        target["--octopus-settings-content-margin"] = SettingsContentMargin.ToCss();
        target["--octopus-settings-page-spacing"] = Px(SettingsPageSpacing);
        target["--octopus-settings-card-padding"] = SettingsCardPadding.ToCss();
        target["--octopus-settings-row-padding"] = SettingsRowPadding.ToCss();
        target["--octopus-settings-agent-header-margin"] = SettingsAgentHeaderMargin.ToCss();
        target["--octopus-settings-agent-detail-margin"] = SettingsAgentDetailMargin.ToCss();
        target["--octopus-settings-agent-detail-spacing"] = Px(SettingsAgentDetailSpacing);
        target["--octopus-settings-field-spacing"] = Px(SettingsFieldSpacing);
        target["--octopus-settings-surface-card-padding"] = SettingsSurfaceCardPadding.ToCss();
        target["--octopus-settings-surface-preview-height"] = Px(SettingsSurfacePreviewHeight);

        target["--octopus-agent-gui-header-height"] = Px(AgentGuiHeaderHeight);
        target["--octopus-agent-gui-stream-margin"] = AgentGuiStreamMargin.ToCss();
        target["--octopus-agent-gui-turn-spacing"] = Px(AgentGuiTurnSpacing);
        target["--octopus-agent-gui-composer-margin"] = AgentGuiComposerMargin.ToCss();
        target["--octopus-agent-gui-composer-padding"] = AgentGuiComposerPadding.ToCss();
        target["--octopus-agent-gui-composer-min-height"] = Px(AgentGuiComposerMinHeight);
        target["--octopus-agent-gui-composer-line-height"] = Px(AgentGuiComposerLineHeight);
        target["--octopus-agent-gui-composer-section-spacing"] = Px(AgentGuiComposerSectionSpacing);
        target["--octopus-agent-gui-composer-toolbar-item-spacing"] = Px(AgentGuiComposerToolbarItemSpacing);
        target["--octopus-agent-gui-composer-toolbar-line-spacing"] = Px(AgentGuiComposerToolbarLineSpacing);
        target["--octopus-agent-gui-composer-toolbar-column-spacing"] = Px(AgentGuiComposerToolbarColumnSpacing);
        target["--octopus-agent-gui-composer-control-height"] = Px(AgentGuiComposerControlHeight);
        target["--octopus-agent-gui-composer-capsule-inner-height"] = Px(AgentGuiComposerCapsuleInnerHeight);
        target["--octopus-agent-gui-composer-send-button-size"] = Px(AgentGuiComposerSendButtonSize);
        target["--octopus-agent-gui-composer-footer-margin"] = AgentGuiComposerFooterMargin.ToCss();
    }

    private static string Px(double value) =>
        value.ToString("0.##", CultureInfo.InvariantCulture) + "px";
}
