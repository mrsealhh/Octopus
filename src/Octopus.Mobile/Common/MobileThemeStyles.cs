using AwAUI.UI;

namespace Octopus.Mobile.Common;

/// <summary>
/// Registers the mobile Arc stylesheet into <see cref="AppStyleSheets"/>.
/// Includes explicit layout guards for issue #410 so stretched mobile buttons inside 2-column grids
/// keep full inner width and never clip or collapse their labels after a narrow/zero-width measure pass.
/// </summary>
public static class MobileThemeStyles
{
    public const string SourceName = "octopus:mobile/styles.css";

    private const string Css = """
        .mob-shell {
            display: flex;
            flex-direction: column;
            width: 100%;
            height: 100%;
            background-color: var(--arc-background);
            color: var(--arc-foreground);
            font-family: var(--arc-font-body);
        }

        .mob-header {
            display: flex;
            flex-direction: row;
            align-items: center;
            justify-content: space-between;
            padding: 10px 16px;
            gap: 10px;
            background-color: var(--arc-surface);
            border-bottom: 1px solid var(--arc-border-subtle);
        }

        .mob-header-titles {
            display: flex;
            flex-direction: column;
            gap: 2px;
            min-width: 0;
            flex: 1;
        }

        .mob-header-title {
            font-size: var(--arc-type-lg);
            font-weight: 700;
            color: var(--arc-foreground);
        }

        .mob-header-subtitle {
            font-size: var(--arc-type-xs);
            color: var(--arc-text-secondary);
        }

        .mob-header-actions {
            display: flex;
            flex-direction: row;
            align-items: center;
            gap: 8px;
        }

        .mob-body {
            display: flex;
            flex-direction: column;
            flex: 1;
            min-height: 0;
            padding: 12px 14px;
            gap: 12px;
        }

        .mob-card {
            display: flex;
            flex-direction: column;
            padding: 14px;
            gap: 10px;
            border-radius: 12px;
            background-color: var(--arc-surface);
            border: 1px solid var(--arc-border-subtle);
        }

        .mob-card-title {
            font-size: var(--arc-type-base);
            font-weight: 600;
            color: var(--arc-foreground);
        }

        .mob-card-muted {
            font-size: var(--arc-type-sm);
            color: var(--arc-text-secondary);
        }

        .mob-pill {
            display: inline-flex;
            align-items: center;
            padding: 2px 8px;
            border-radius: 999px;
            font-size: var(--arc-type-xs);
            font-weight: 600;
            background-color: var(--arc-surface-muted);
            color: var(--arc-text-secondary);
        }

        .mob-pill-success {
            background-color: var(--arc-success-subtle);
            color: var(--arc-success);
        }

        .mob-pill-warning {
            background-color: var(--arc-warning-subtle);
            color: var(--arc-warning);
        }

        .mob-pill-danger {
            background-color: var(--arc-danger-subtle);
            color: var(--arc-danger);
        }

        .mob-pill-accent {
            background-color: var(--arc-accent-subtle);
            color: var(--arc-accent);
        }

        /* Issue #410 guard: 2-column button grid and full-width touch buttons never clip labels on narrow measure. */
        .mob-btn-row-2col {
            display: flex;
            flex-direction: row;
            width: 100%;
            gap: 10px;
            align-items: stretch;
        }

        .mob-btn-col {
            display: flex;
            flex-direction: column;
            flex: 1 1 0;
            min-width: 0;
            align-items: stretch;
        }

        .mob-btn-stretch {
            width: 100%;
            min-height: 44px;
            display: flex;
            flex-direction: row;
            align-items: center;
            justify-content: center;
            text-align: center;
            white-space: nowrap;
        }

        .mob-section-title {
            font-size: var(--arc-type-xs);
            font-weight: 600;
            color: var(--arc-text-muted);
            padding: 0 4px;
        }

        .mob-row {
            display: flex;
            flex-direction: row;
            align-items: center;
            gap: 10px;
            min-width: 0;
        }

        .mob-col {
            display: flex;
            flex-direction: column;
            gap: 4px;
            min-width: 0;
            flex: 1;
        }

        .mob-user-bubble {
            align-self: flex-end;
            max-width: 86%;
            padding: 10px 14px;
            border-radius: 14px;
            background-color: var(--arc-accent);
            color: var(--arc-accent-foreground);
        }

        .mob-assistant-block {
            display: flex;
            flex-direction: column;
            gap: 8px;
            padding: 8px 4px;
        }

        .mob-step-row {
            display: flex;
            flex-direction: row;
            align-items: center;
            gap: 6px;
            padding: 4px 8px;
            border-radius: 8px;
            background-color: var(--arc-surface-muted);
            font-size: var(--arc-type-xs);
            color: var(--arc-text-secondary);
        }

        .mob-perm-strip {
            display: flex;
            flex-direction: column;
            gap: 10px;
            padding: 12px;
            border-radius: 10px;
            border-left: 3px solid var(--arc-warning);
            background-color: var(--arc-surface);
        }

        .mob-composer {
            display: flex;
            flex-direction: column;
            gap: 8px;
            padding: 10px 12px;
            background-color: var(--arc-surface);
            border-top: 1px solid var(--arc-border-subtle);
        }

        .mob-composer-row {
            display: flex;
            flex-direction: row;
            align-items: center;
            gap: 8px;
        }

        .mob-voice-bar {
            display: flex;
            flex-direction: row;
            align-items: center;
            justify-content: center;
            min-height: 44px;
            border-radius: 10px;
            padding: 8px 14px;
            background-color: var(--arc-accent-subtle);
            color: var(--arc-accent);
            font-weight: 600;
            gap: 8px;
        }

        .mob-autocomplete {
            display: flex;
            flex-direction: column;
            gap: 4px;
            padding: 8px;
            border-radius: 10px;
            background-color: var(--arc-surface-raised);
            border: 1px solid var(--arc-border);
        }

        .mob-term-host {
            display: flex;
            flex-direction: column;
            flex: 1;
            min-height: 220px;
            width: 100%;
            background-color: #0D1117;
        }

        .mob-shortcut-bar {
            display: flex;
            flex-direction: row;
            flex-wrap: wrap;
            align-items: center;
            gap: 6px;
            padding: 8px 10px;
            background-color: var(--arc-surface);
            border-top: 1px solid var(--arc-border-subtle);
        }

        .mob-chip {
            padding: 6px 10px;
            border-radius: 8px;
            background-color: var(--arc-surface-muted);
            color: var(--arc-foreground);
            font-size: var(--arc-type-xs);
            font-family: var(--arc-font-mono);
            font-weight: 600;
        }

        .mob-code-view {
            padding: 12px;
            border-radius: 10px;
            background-color: var(--arc-surface-muted);
            font-family: var(--arc-font-mono);
            font-size: 12px;
            color: var(--arc-foreground);
            white-space: pre-wrap;
        }

        .mob-diff-container {
            display: flex;
            flex-direction: column;
            border-radius: 10px;
            overflow: hidden;
            background-color: var(--arc-surface);
            border: 1px solid var(--arc-border-subtle);
            font-family: var(--arc-font-mono);
            font-size: 12px;
        }

        .mob-diff-line {
            padding: 2px 10px;
            font-family: var(--arc-font-mono);
            font-size: 12px;
            line-height: 1.45;
        }

        .mob-diff-added {
            background-color: rgba(34, 197, 94, 0.14);
            color: var(--arc-success);
        }

        .mob-diff-removed {
            background-color: rgba(239, 68, 68, 0.14);
            color: var(--arc-danger);
        }

        .mob-diff-hunk {
            background-color: var(--arc-accent-subtle);
            color: var(--arc-accent);
            font-weight: 600;
        }

        .mob-diff-note {
            background-color: var(--arc-surface-muted);
            color: var(--arc-text-muted);
        }

        .mob-diff-context {
            color: var(--arc-foreground);
        }

        .mob-banner-warn {
            display: flex;
            flex-direction: row;
            align-items: center;
            justify-content: space-between;
            gap: 10px;
            padding: 10px 14px;
            background-color: var(--arc-warning-subtle);
            border-bottom: 1px solid var(--arc-border-subtle);
        }

        .mob-image-preview {
            max-width: 100%;
            max-height: 360px;
            border-radius: 8px;
            object-fit: contain;
            display: block;
        }

        .mob-avatar {
            display: flex;
            align-items: center;
            justify-content: center;
            border-radius: 10px;
            font-weight: 700;
            color: #FFFFFF;
        }

        .mob-avatar-svg {
            background-color: var(--arc-surface-muted);
            color: var(--arc-foreground);
            border: 1px solid var(--arc-border-subtle);
        }

        .mob-agent-svg {
            display: block;
        }

        .mob-chip-wrap {
            display: flex;
            flex-direction: row;
            flex-wrap: wrap;
            gap: 8px;
            align-items: center;
        }

        .mob-chip-selectable {
            display: inline-flex;
            align-items: center;
            gap: 6px;
            padding: 6px 12px;
            border-radius: 999px;
            font-size: var(--arc-type-xs);
            font-weight: 600;
            background-color: var(--arc-surface-muted);
            color: var(--arc-foreground);
            border: 1px solid var(--arc-border-subtle);
        }

        .mob-chip-selected {
            background-color: var(--arc-accent);
            color: var(--arc-accent-foreground);
            border-color: var(--arc-accent);
        }

        .mob-week-strip {
            display: flex;
            flex-direction: row;
            gap: 6px;
            width: 100%;
            align-items: stretch;
        }

        .mob-day-chip {
            display: flex;
            flex-direction: column;
            flex: 1 1 0;
            min-width: 0;
            align-items: center;
            justify-content: center;
            gap: 3px;
            padding: 8px 4px;
            border-radius: 10px;
            background-color: var(--arc-surface);
            border: 1px solid var(--arc-border-subtle);
            color: var(--arc-foreground);
        }

        .mob-day-chip-selected {
            background-color: var(--arc-accent);
            border-color: var(--arc-accent);
            color: var(--arc-accent-foreground);
        }

        .mob-day-chip-today {
            border-color: var(--arc-accent);
        }

        .mob-day-dot {
            width: 6px;
            height: 6px;
            border-radius: 999px;
            background-color: var(--arc-accent);
        }

        .mob-day-dot-overdue {
            background-color: var(--arc-danger);
        }

        .mob-day-dot-needs {
            background-color: var(--arc-warning);
        }

        .mob-progress-track {
            width: 100%;
            height: 8px;
            border-radius: 999px;
            background-color: var(--arc-surface-muted);
            overflow: hidden;
        }

        .mob-progress-fill {
            height: 100%;
            border-radius: 999px;
            background-color: var(--arc-accent);
        }

        .mob-progress-fill-warn {
            background-color: var(--arc-warning);
        }

        .mob-progress-fill-danger {
            background-color: var(--arc-danger);
        }

        .mob-grid-2col {
            display: flex;
            flex-direction: row;
            flex-wrap: wrap;
            gap: 10px;
        }

        .mob-stat-tile {
            display: flex;
            flex-direction: column;
            flex: 1 1 44%;
            min-width: 120px;
            padding: 10px 12px;
            border-radius: 10px;
            background-color: var(--arc-surface-muted);
            gap: 2px;
        }
        """;

    public static void Register() => AppStyleSheets.RegisterOrUpdate(Css, SourceName);
}
