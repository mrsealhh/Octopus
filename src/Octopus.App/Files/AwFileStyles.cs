using AwAUI.UI;

namespace Octopus.App.Files;

/// <summary>
/// Registers Arc-aligned CSS styles for <see cref="AwFileTabView"/> and <see cref="AwDiffTabView"/>:
/// checkerboard transparency backdrop for image/SVG viewers, interactive pan/zoom viewport, responsive video
/// container, and 3-way merge conflict resolution bar and hunk cards.
/// </summary>
public static class AwFileStyles
{
    public const string SourceName = "octopus:files/styles.css";

    private static int s_registered;

    public static string Css => """
        .octo-file-media-viewport {
            position: relative;
            display: flex;
            align-items: center;
            justify-content: center;
            flex: 1;
            min-width: 0;
            min-height: 0;
            width: 100%;
            height: 100%;
            overflow: hidden;
            padding: 16px;
            background-color: var(--arc-surface-muted);
            cursor: grab;
            user-select: none;
            box-sizing: border-box;
        }

        .octo-file-media-viewport.panning {
            cursor: grabbing;
        }

        .octo-file-checkerboard {
            background-color: var(--arc-background);
            background-image:
                linear-gradient(45deg, var(--arc-border-subtle) 25%, transparent 25%),
                linear-gradient(-45deg, var(--arc-border-subtle) 25%, transparent 25%),
                linear-gradient(45deg, transparent 75%, var(--arc-border-subtle) 75%),
                linear-gradient(-45deg, transparent 75%, var(--arc-border-subtle) 75%);
            background-size: 16px 16px;
            background-position: 0 0, 0 8px, 8px -8px, -8px 0;
        }

        .octo-file-image-frame {
            display: flex;
            align-items: center;
            justify-content: center;
            border: 1px solid var(--arc-border-subtle);
            border-radius: var(--arc-radius-control, 6px);
            box-shadow: 0 4px 18px #00000018;
            overflow: hidden;
            max-width: 100%;
            max-height: 100%;
        }

        .octo-file-image-frame.zoomed {
            max-width: none;
            max-height: none;
        }

        .octo-file-video-viewport {
            display: flex;
            align-items: center;
            justify-content: center;
            flex: 1;
            min-width: 0;
            min-height: 0;
            width: 100%;
            height: 100%;
            padding: 16px;
            background-color: var(--arc-surface-muted);
            box-sizing: border-box;
        }

        .octo-file-video-box {
            display: flex;
            align-items: center;
            justify-content: center;
            flex: 1;
            width: 100%;
            height: 100%;
            min-width: 0;
            min-height: 0;
            border-radius: var(--arc-radius-control, 6px);
            overflow: hidden;
            background-color: #000000;
        }

        .octo-merge-conflict-bar {
            display: flex;
            flex-direction: column;
            gap: 8px;
            padding: 8px 12px;
            background-color: var(--arc-surface-muted);
            border-bottom: 1px solid var(--arc-border-subtle);
            flex-shrink: 0;
        }

        .octo-merge-conflict-top {
            display: flex;
            flex-direction: row;
            align-items: center;
            justify-content: space-between;
            flex-wrap: wrap;
            gap: 8px;
        }

        .octo-merge-hunk-list {
            display: flex;
            flex-direction: column;
            gap: 6px;
            max-height: 176px;
            overflow-y: auto;
        }

        .octo-merge-hunk-card {
            display: flex;
            flex-direction: row;
            align-items: center;
            justify-content: space-between;
            gap: 10px;
            padding: 6px 10px;
            border-radius: var(--arc-radius-control, 6px);
            background-color: var(--arc-background);
            border: 1px solid var(--arc-border-subtle);
        }

        .octo-inline-ai-bar {
            display: flex;
            flex-direction: column;
            gap: 8px;
            padding: 8px 12px;
            background-color: var(--arc-surface);
            border-bottom: 1px solid var(--arc-border-subtle);
            flex-shrink: 0;
            box-sizing: border-box;
        }

        .octo-inline-ai-top {
            display: flex;
            flex-direction: row;
            align-items: center;
            gap: 8px;
            min-width: 0;
        }

        .octo-inline-ai-segmented {
            display: inline-flex;
            flex-direction: row;
            align-items: center;
            padding: 2px;
            gap: 2px;
            border-radius: var(--arc-radius-control, 6px);
            background-color: var(--arc-surface-muted);
            border: 1px solid var(--arc-border-subtle);
            flex-shrink: 0;
        }

        .octo-inline-ai-seg-item {
            display: inline-flex;
            align-items: center;
            justify-content: center;
            height: 22px;
            padding: 0 8px;
            border-radius: 4px;
            font-size: var(--arc-type-xs, 11.5px);
            font-weight: 500;
            color: var(--arc-text-secondary);
            cursor: pointer;
            user-select: none;
            transition: background-color 120ms ease, color 120ms ease;
        }

        .octo-inline-ai-seg-item:hover {
            color: var(--arc-foreground);
        }

        .octo-inline-ai-seg-item.active {
            background-color: var(--arc-background);
            color: var(--arc-foreground);
            font-weight: 600;
        }

        .octo-inline-ai-loading {
            display: inline-flex;
            flex-direction: row;
            align-items: center;
            gap: 6px;
            flex-shrink: 0;
        }

        .octo-inline-ai-error {
            display: flex;
            flex-direction: row;
            align-items: center;
            gap: 6px;
            padding: 6px 8px;
            border-radius: var(--arc-radius-control, 6px);
            border: 1px solid var(--arc-danger);
            background-color: var(--octopus-danger-tint-background, var(--arc-surface-muted));
            color: var(--arc-danger);
            font-size: var(--arc-type-xs, 11.5px);
        }

        .octo-inline-ai-result {
            display: flex;
            flex-direction: column;
            gap: 6px;
            padding: 8px 10px;
            border-radius: var(--arc-radius-control, 6px);
            border: 1px solid var(--arc-border-subtle);
            background-color: var(--arc-background);
        }

        .octo-inline-ai-actions {
            display: flex;
            flex-direction: row;
            align-items: center;
            justify-content: space-between;
            gap: 8px;
            flex-wrap: wrap;
        }

        .octo-inline-ai-response {
            font-size: var(--arc-type-sm, 12.5px);
            line-height: 1.45;
            color: var(--arc-foreground);
            white-space: pre-wrap;
            max-height: 180px;
            overflow-y: auto;
        }

        .octo-inline-ai-diff-preview {
            display: flex;
            flex-direction: column;
            gap: 1px;
            padding: 6px 8px;
            border-radius: 5px;
            background-color: var(--arc-surface-muted);
            font-family: var(--arc-font-mono);
            font-size: 11.5px;
            line-height: 1.4;
            max-height: 180px;
            overflow-y: auto;
        }

        .octo-inline-ai-diff-line {
            white-space: pre-wrap;
            word-break: break-word;
            padding: 0 4px;
            border-radius: 2px;
        }

        .octo-inline-ai-diff-line.added {
            color: var(--arc-success);
            background-color: var(--octopus-success-tint-background, transparent);
        }

        .octo-inline-ai-diff-line.removed {
            color: var(--arc-danger);
            background-color: var(--octopus-danger-tint-background, transparent);
        }

        .octo-inline-ai-diff-line.muted {
            color: var(--arc-text-muted);
        }

        .octo-ghost-completion-bar {
            display: flex;
            flex-direction: row;
            align-items: center;
            justify-content: space-between;
            gap: 10px;
            padding: 5px 12px;
            background-color: var(--arc-surface-muted);
            border-bottom: 1px solid var(--arc-border-subtle);
            flex-shrink: 0;
            box-sizing: border-box;
        }

        .octo-ghost-completion-main {
            display: flex;
            flex-direction: row;
            align-items: center;
            gap: 8px;
            flex: 1;
            min-width: 0;
        }

        .octo-ghost-completion-preview {
            flex: 1;
            min-width: 0;
            padding: 3px 8px;
            border-radius: 4px;
            background-color: var(--arc-background);
            border: 1px solid var(--arc-border-subtle);
            font-family: var(--arc-font-mono);
            font-size: 11.5px;
            line-height: 1.35;
            color: var(--arc-text-secondary);
            white-space: pre-wrap;
            word-break: break-word;
            max-height: 54px;
            overflow-y: auto;
        }

        .octo-ghost-completion-actions {
            display: flex;
            flex-direction: row;
            align-items: center;
            gap: 4px;
            flex-shrink: 0;
        }

        .octo-file-editor-split {
            display: flex;
            flex-direction: row;
            flex: 1;
            min-width: 0;
            min-height: 0;
            width: 100%;
            height: 100%;
        }

        .octo-editor-chat-panel {
            display: flex;
            flex-direction: column;
            width: 360px;
            min-width: 280px;
            max-width: 48%;
            height: 100%;
            min-height: 0;
            flex-shrink: 0;
            background-color: var(--arc-surface);
            border-left: 1px solid var(--arc-border-subtle);
            box-sizing: border-box;
        }

        .octo-editor-chat-header {
            display: flex;
            flex-direction: row;
            align-items: center;
            justify-content: space-between;
            gap: 6px;
            padding: 8px 10px;
            background-color: var(--arc-surface-muted);
            border-bottom: 1px solid var(--arc-border-subtle);
            flex-shrink: 0;
        }

        .octo-editor-chat-context {
            display: flex;
            flex-direction: row;
            align-items: center;
            justify-content: space-between;
            gap: 8px;
            padding: 6px 10px;
            border-bottom: 1px solid var(--arc-border-subtle);
            flex-shrink: 0;
        }

        .octo-editor-chat-body {
            display: flex;
            flex-direction: column;
            flex: 1;
            min-height: 0;
            overflow: hidden;
        }

        .octo-editor-chat-empty {
            display: flex;
            flex-direction: column;
            gap: 10px;
            padding: 20px 14px;
        }

        .octo-editor-chat-messages {
            display: flex;
            flex-direction: column;
            gap: 10px;
            padding: 10px;
            width: 100%;
            box-sizing: border-box;
        }

        .octo-editor-chat-bubble-user {
            align-self: flex-end;
            max-width: 90%;
            padding: 7px 10px;
            border-radius: 8px;
            background-color: var(--arc-accent-subtle, var(--arc-surface-muted));
            border: 1px solid var(--arc-border-subtle);
            color: var(--arc-foreground);
            font-size: var(--arc-type-sm, 12.5px);
            line-height: 1.45;
            white-space: pre-wrap;
            word-break: break-word;
        }

        .octo-editor-chat-bubble-assistant {
            display: flex;
            flex-direction: column;
            gap: 6px;
            padding: 8px 10px;
            border-radius: 8px;
            background-color: var(--arc-surface-muted);
            border: 1px solid var(--arc-border-subtle);
            color: var(--arc-foreground);
            font-size: var(--arc-type-sm, 12.5px);
            line-height: 1.45;
        }

        .octo-editor-chat-turn-actions {
            display: flex;
            flex-direction: row;
            align-items: center;
            gap: 6px;
            flex-wrap: wrap;
        }

        .octo-editor-chat-footer {
            display: flex;
            flex-direction: column;
            gap: 6px;
            padding: 8px 10px;
            background-color: var(--arc-surface-muted);
            border-top: 1px solid var(--arc-border-subtle);
            flex-shrink: 0;
        }

        .octo-editor-chat-footer-row {
            display: flex;
            flex-direction: row;
            align-items: center;
            justify-content: space-between;
            gap: 6px;
        }

        .octo-md-checklist-bar {
            display: flex;
            flex-direction: column;
            gap: 6px;
            padding: 8px 16px;
            background-color: var(--arc-surface-muted);
            border-bottom: 1px solid var(--arc-border-subtle);
            flex-shrink: 0;
            box-sizing: border-box;
        }

        .octo-md-checklist-header {
            display: flex;
            flex-direction: row;
            align-items: center;
            justify-content: space-between;
            gap: 8px;
        }

        .octo-md-checklist-title {
            display: inline-flex;
            flex-direction: row;
            align-items: center;
            gap: 6px;
            font-size: var(--arc-type-xs, 11.5px);
            font-weight: 600;
            color: var(--arc-foreground);
        }

        .octo-md-checklist-summary {
            font-size: var(--arc-type-xs, 11.5px);
            color: var(--arc-text-secondary);
        }

        .octo-md-checklist-items {
            display: flex;
            flex-direction: column;
            gap: 4px;
            max-height: 168px;
            overflow-y: auto;
        }

        .octo-md-checklist-row {
            display: inline-flex;
            flex-direction: row;
            align-items: center;
            align-self: flex-start;
            gap: 6px;
            min-width: 0;
        }
        """;

    public static void EnsureRegistered()
    {
        if (Interlocked.Exchange(ref s_registered, 1) == 0)
        {
            AppStyleSheets.RegisterOrUpdate(Css, SourceName);
        }
    }
}
