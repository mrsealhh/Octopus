using AwAUI.UI;

namespace Octopus.App.Terminals;

/// <summary>
/// Registers Arc-aligned CSS styles for AwAUI terminal tabs, floating search bar, paste preview,
/// and interactive account login terminals.
/// </summary>
public static class AwTerminalStyles
{
    public const string SourceName = "octopus:terminals/styles.css";

    private static int s_registered;

    public static string Css => """
        .aw-terminal-tab {
            display: flex;
            flex-direction: column;
            width: 100%;
            height: 100%;
            min-width: 0;
            min-height: 0;
            background-color: var(--arc-background);
            color: var(--arc-foreground);
        }

        .aw-terminal-header {
            display: flex;
            flex-direction: row;
            align-items: center;
            justify-content: space-between;
            gap: 8px;
            min-height: 32px;
            padding: 4px 10px;
            background-color: var(--arc-surface-muted);
            border-bottom: 1px solid var(--arc-border-subtle);
            flex-shrink: 0;
        }

        .aw-terminal-header-left {
            display: flex;
            flex-direction: row;
            align-items: center;
            gap: 6px;
            min-width: 0;
            flex: 1;
            flex-wrap: wrap;
        }

        .aw-terminal-header-actions {
            display: flex;
            flex-direction: row;
            align-items: center;
            gap: 4px;
            flex-shrink: 0;
        }

        .aw-terminal-pill {
            display: inline-flex;
            flex-direction: row;
            align-items: center;
            gap: 4px;
            padding: 2px 7px;
            border-radius: 999px;
            font-size: var(--arc-type-xs);
            font-weight: 600;
            background-color: var(--arc-surface);
            border: 1px solid var(--arc-border);
            color: var(--arc-foreground);
        }

        .aw-terminal-pill.warning {
            border-color: var(--arc-warning);
            color: var(--arc-warning);
        }

        .aw-terminal-pill.accent {
            background-color: var(--arc-accent-subtle);
            border-color: transparent;
            color: var(--arc-accent-strong);
            font-family: var(--arc-font-mono);
        }

        .aw-terminal-status-dot {
            width: 7px;
            height: 7px;
            border-radius: 999px;
            background-color: var(--arc-text-muted);
            flex-shrink: 0;
        }

        .aw-terminal-status-dot.running {
            background-color: var(--arc-success);
        }

        .aw-terminal-status-dot.exited {
            background-color: var(--arc-warning);
        }

        .aw-terminal-status-dot.error {
            background-color: var(--arc-danger);
        }

        .aw-terminal-host {
            position: relative;
            display: flex;
            flex-direction: column;
            flex: 1;
            min-width: 0;
            min-height: 0;
            overflow: hidden;
        }

        .aw-terminal-search-overlay {
            position: absolute;
            top: 8px;
            right: 14px;
            z-index: 20;
        }

        .aw-terminal-search-bar {
            display: flex;
            flex-direction: row;
            align-items: center;
            gap: 4px;
            padding: 6px;
            background-color: var(--arc-background);
            border: 1px solid var(--arc-border);
            border-radius: var(--arc-radius-panel, 10px);
            box-shadow: 0 4px 16px rgba(0, 0, 0, 0.22);
        }

        .aw-terminal-context-backdrop {
            position: absolute;
            inset: 0;
            z-index: 29;
            background-color: transparent;
        }

        .aw-terminal-context-menu {
            position: absolute;
            z-index: 30;
            min-width: 204px;
            padding: 5px;
            display: flex;
            flex-direction: column;
            gap: 2px;
            background-color: var(--arc-surface-raised, var(--arc-background));
            border: 1px solid var(--arc-border);
            border-radius: var(--arc-radius-panel, 10px);
            box-shadow: 0 8px 24px rgba(0, 0, 0, 0.28);
            outline: none;
        }

        .aw-terminal-context-item {
            display: flex;
            flex-direction: row;
            align-items: center;
            gap: 8px;
            padding: 6px 10px;
            border-radius: 6px;
            font-size: var(--arc-type-xs);
            color: var(--arc-foreground);
            cursor: pointer;
        }

        .aw-terminal-context-item:hover {
            background-color: var(--arc-surface-muted);
        }

        .aw-terminal-context-separator {
            height: 1px;
            margin: 3px 6px;
            background-color: var(--arc-border-subtle);
        }

        .aw-terminal-connect-card {
            position: absolute;
            top: 24px;
            left: 50%;
            width: 520px;
            max-width: 92%;
            padding: 16px 18px;
            display: flex;
            flex-direction: column;
            gap: 10px;
            background-color: var(--arc-background);
            border: 1px solid var(--arc-border-subtle);
            border-radius: var(--arc-radius-control, 8px);
            z-index: 15;
        }

        .aw-terminal-paste-bar {
            display: flex;
            flex-direction: column;
            gap: 8px;
            padding: 10px 12px;
            background-color: var(--arc-surface);
            border-bottom: 1px solid var(--arc-border);
            flex-shrink: 0;
        }

        .aw-paste-preview {
            display: flex;
            flex-direction: column;
            gap: 6px;
        }

        .aw-paste-preview-box {
            padding: 10px 12px;
            background-color: var(--arc-surface-muted);
            border: 1px solid var(--arc-border-subtle);
            border-radius: var(--arc-radius-control, 8px);
            font-family: var(--arc-font-mono);
            font-size: var(--arc-type-sm);
            color: var(--arc-foreground);
            white-space: pre;
            overflow: hidden;
        }

        .aw-login-terminal {
            display: flex;
            flex-direction: column;
            gap: 8px;
            width: 100%;
        }

        .aw-login-terminal-frame {
            display: flex;
            flex-direction: column;
            border: 1px solid var(--arc-border);
            border-radius: var(--arc-radius-control, 8px);
            overflow: hidden;
            background-color: var(--arc-background);
        }

        .aw-login-terminal-bar {
            display: flex;
            flex-direction: row;
            align-items: center;
            justify-content: space-between;
            gap: 8px;
            padding: 6px 10px;
            background-color: var(--arc-surface-muted);
            border-bottom: 1px solid var(--arc-border-subtle);
        }

        .aw-login-terminal-status {
            display: flex;
            flex-direction: row;
            align-items: center;
            gap: 8px;
            min-width: 0;
            flex: 1;
        }

        .aw-login-terminal-actions {
            display: flex;
            flex-direction: row;
            align-items: center;
            gap: 6px;
            flex-shrink: 0;
        }
        """;

    public static void EnsureRegistered()
    {
        if (Interlocked.Exchange(ref s_registered, 1) == 0)
        {
            AppStyleSheets.Register(Css, SourceName);
        }
    }
}
