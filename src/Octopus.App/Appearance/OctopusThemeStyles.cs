using AwAUI.UI;

namespace Octopus.App.Appearance;

/// <summary>
/// Registers Octopus's static Arc-aligned CSS design tokens and base workbench styles
/// (1:1 port of light/dark adaptive brushes and base rules from <c>src/Octopus.App/Common/AppStyles.axaml</c>).
/// </summary>
public static class OctopusThemeStyles
{
    public const string SourceName = "octopus:appearance/tokens.css";

    /// <summary>Static CSS defining Octopus light/dark semantic tokens and shared Arc-compatible workbench classes.</summary>
    public static string Css => """
        :root,
        [data-arc-theme="light"] {
            --octopus-cloud-foreground: #0284C7;
            --octopus-cloud-subtle: #0284C718;
            --octopus-cloud-border: #0284C74D;
            --octopus-cloud-strip-background: #0284C712;
            --octopus-cloud-strip-border: #0284C72E;
            --octopus-warning-badge-foreground: #1C1405;
            --octopus-warning-tint-background: #D9770624;
            --octopus-warning-tint-border: #D9770655;
            --octopus-success-tint-background: #16A34A1A;
            --octopus-success-strong-background: #16A34A38;
            --octopus-danger-tint-background: #DC26261A;
            --octopus-danger-tint-border: #DC26264D;
            --octopus-peer-tint-background: #6366F114;
            --octopus-peer-tint-border: #6366F13D;
            --octopus-scrim-medium: #00000078;
            --octopus-scrim-strong: #00000099;
            --octopus-scrim-clear: #00000001;
            --octopus-permission-thumb-background: #FFFFFF;
            --octopus-engine-row-hover-bg: #0F172A0E;
            --octopus-engine-tab-selected-bg: #E3EEFF;
            --octopus-engine-tab-selected-border: #93B4F5;
            --octopus-engine-footer-pill-bg: #0F172A0A;
            --octopus-engine-footer-pill-hover-bg: #0F172A12;
            --octopus-engine-footer-pill-border: #0F172A18;
            --octopus-engine-fast-on-bg: #FEF3C7;
            --octopus-engine-fast-on-hover-bg: #FDE68A;
            --octopus-engine-fast-on-border: #F59E0B;
            --octopus-engine-fast-on-fg: #92400E;
            --octopus-engine-fast-on-icon: #D97706;
            --octopus-console-background: #0E1015;
            --octopus-console-border: #262A34;
            --octopus-console-divider: #FFFFFF1A;
            --octopus-console-foreground: #D8DCE6;
            --octopus-console-muted: #6C7384;
            --octopus-console-info: #7DD3FC;
            --octopus-console-success: #4ADE80;
            --octopus-console-danger: #F87171;
            --octopus-console-danger-soft: #FCA5A5;
            --octopus-brand-accent: #FF7A38;
            --octopus-brand-accent-tint: #FF7A3822;
            --octopus-brand-accent-hover: #FF7A3814;
            --octopus-brand-purple: #A78BFA;
            --octopus-brand-purple-tint: #8B5CF622;
            --octopus-traffic-red: #FF5F57;
            --octopus-traffic-yellow: #FEBC2E;
            --octopus-traffic-green: #28C840;
            --octopus-brand-accent-gradient: linear-gradient(135deg, #FF7A38 0%, #FF9F43 100%);
        }

        [data-arc-theme="dark"] {
            --octopus-cloud-foreground: #38BDF8;
            --octopus-cloud-subtle: #38BDF824;
            --octopus-cloud-border: #38BDF85C;
            --octopus-cloud-strip-background: #38BDF814;
            --octopus-cloud-strip-border: #38BDF833;
            --octopus-warning-badge-foreground: #1C1405;
            --octopus-warning-tint-background: #F59E0B22;
            --octopus-warning-tint-border: #F5A5244D;
            --octopus-success-tint-background: #22C55E1F;
            --octopus-success-strong-background: #22C55E44;
            --octopus-danger-tint-background: #EF444422;
            --octopus-danger-tint-border: #EF444455;
            --octopus-peer-tint-background: #8B8BF514;
            --octopus-peer-tint-border: #8B8BF53D;
            --octopus-scrim-medium: #00000078;
            --octopus-scrim-strong: #00000099;
            --octopus-scrim-clear: #00000001;
            --octopus-permission-thumb-background: #FFFFFF;
            --octopus-engine-row-hover-bg: #FFFFFF18;
            --octopus-engine-tab-selected-bg: #243558;
            --octopus-engine-tab-selected-border: #3C568A;
            --octopus-engine-footer-pill-bg: #FFFFFF11;
            --octopus-engine-footer-pill-hover-bg: #FFFFFF1A;
            --octopus-engine-footer-pill-border: #FFFFFF18;
            --octopus-engine-fast-on-bg: #2D2410;
            --octopus-engine-fast-on-hover-bg: #3A2E14;
            --octopus-engine-fast-on-border: #5C4716;
            --octopus-engine-fast-on-fg: #F7F0DC;
            --octopus-engine-fast-on-icon: #F5B82E;
            --octopus-console-background: #0E1015;
            --octopus-console-border: #262A34;
            --octopus-console-divider: #FFFFFF1A;
            --octopus-console-foreground: #D8DCE6;
            --octopus-console-muted: #6C7384;
            --octopus-console-info: #7DD3FC;
            --octopus-console-success: #4ADE80;
            --octopus-console-danger: #F87171;
            --octopus-console-danger-soft: #FCA5A5;
            --octopus-brand-accent: #FF7A38;
            --octopus-brand-accent-tint: #FF7A3822;
            --octopus-brand-accent-hover: #FF7A3814;
            --octopus-brand-purple: #A78BFA;
            --octopus-brand-purple-tint: #8B5CF622;
            --octopus-traffic-red: #FF5F57;
            --octopus-traffic-yellow: #FEBC2E;
            --octopus-traffic-green: #28C840;
            --octopus-brand-accent-gradient: linear-gradient(135deg, #FF7A38 0%, #FF9F43 100%);
        }

        .octopus-shell {
            display: flex;
            flex-direction: column;
            width: 100%;
            height: 100%;
            background-color: var(--octopus-theme-window-background, var(--arc-surface-muted));
            color: var(--arc-foreground);
            font-family: var(--arc-font-body);
            font-size: var(--arc-type-base);
        }

        .octopus-topbar {
            display: flex;
            flex-direction: row;
            align-items: center;
            justify-content: space-between;
            height: var(--octopus-top-row-height, 34px);
            padding: 0 12px;
            background-color: var(--octopus-theme-title-bar-background, transparent);
            border-bottom: 1px solid var(--octopus-theme-workspace-border, var(--arc-border-subtle));
        }

        .octopus-workbench {
            display: flex;
            flex-direction: row;
            flex: 1;
            min-height: 0;
        }

        .octopus-rail {
            display: flex;
            flex-direction: column;
            align-items: center;
            width: var(--octopus-rail-width, 46px);
            padding: 6px 0;
            gap: var(--octopus-rail-spacing, 2px);
            background-color: var(--octopus-theme-activity-bar-background, var(--arc-surface-muted));
            border-right: 1px solid var(--octopus-theme-activity-bar-border, var(--arc-border-subtle));
        }

        .octopus-workspace {
            display: flex;
            flex-direction: column;
            flex: 1;
            min-width: 0;
            min-height: 0;
            padding: 16px;
            gap: 12px;
            background-color: var(--octopus-theme-workspace-background, var(--arc-background));
        }

        .octopus-row {
            display: flex;
            flex-direction: row;
            align-items: center;
            background-color: transparent;
            color: var(--arc-text-secondary);
            border-radius: var(--octopus-theme-row-corner-radius, var(--arc-radius-control));
            cursor: pointer;
        }

        .octopus-row:hover {
            background-color: var(--octopus-theme-list-hover-background, var(--arc-border-subtle));
        }

        .octopus-row.selected {
            color: var(--octopus-theme-list-active-foreground, var(--arc-foreground));
            background-color: var(--octopus-theme-list-active-background, var(--arc-border));
        }

        .octopus-row.waiting {
            background-color: var(--arc-warning-subtle);
        }

        .octopus-code-view {
            font-family: var(--arc-font-mono);
            font-size: 13px;
        }

        .octopus-agent-tile {
            display: flex;
            align-items: center;
            justify-content: center;
            color: #FFFFFF;
            font-weight: 700;
            flex-shrink: 0;
        }

        .octopus-icon-inline {
            display: inline-flex;
            align-items: center;
            justify-content: center;
            flex-shrink: 0;
        }
        """;

    /// <summary>Registers the Octopus static token stylesheet once with AwAUI's global <see cref="AppStyleSheets"/>.</summary>
    public static AppStyleSheet Register() => AppStyleSheets.Register(Css, SourceName);
}
