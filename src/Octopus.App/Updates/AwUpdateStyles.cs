using AwAUI.UI;

namespace Octopus.App.Updates;

/// <summary>Registers Arc-aligned static CSS styles for Update Card and Release Notes dialog.</summary>
public static class AwUpdateStyles
{
    public const string SourceName = "octopus:updates/styles.css";

    private static int s_registered;

    public static string Css => """
        .octo-update-card {
            display: flex;
            flex-direction: column;
            gap: 10px;
            width: 364px;
            max-width: 94vw;
            padding: 14px 16px;
            border-radius: var(--arc-radius-panel, 12px);
            background-color: var(--arc-background);
            border: 1px solid var(--arc-border);
            box-shadow: 0 10px 28px #00000038;
            color: var(--arc-foreground);
            font-family: var(--arc-font-body);
            box-sizing: border-box;
        }

        .octo-update-icon {
            display: inline-flex;
            align-items: center;
            justify-content: center;
            width: 28px;
            height: 28px;
            border-radius: 8px;
            background-color: var(--arc-accent-subtle);
            color: var(--arc-accent-strong);
            flex-shrink: 0;
        }

        .octo-update-icon.ready {
            background-color: var(--arc-accent-subtle);
            color: var(--arc-success);
        }

        .octo-update-icon.failed {
            background-color: var(--arc-warning-subtle);
            color: var(--arc-warning);
        }

        .octo-update-footer {
            display: flex;
            flex-direction: row;
            align-items: center;
            justify-content: flex-end;
            flex-wrap: wrap;
            gap: 6px;
            padding-top: 8px;
            border-top: 1px solid var(--arc-border-subtle);
        }

        .octo-update-notes-dialog {
            display: flex;
            flex-direction: column;
            gap: 12px;
            width: 560px;
            max-width: 94vw;
            padding: 18px 20px;
            border-radius: var(--arc-radius-panel, 12px);
            background-color: var(--arc-background);
            border: 1px solid var(--arc-border);
            box-shadow: 0 20px 56px #00000048;
            color: var(--arc-foreground);
            font-family: var(--arc-font-body);
            outline: none;
            box-sizing: border-box;
        }

        .octo-update-notes-body {
            max-height: 380px;
            overflow-y: auto;
            padding: 10px 12px;
            border-radius: var(--arc-radius-control, 8px);
            background-color: var(--arc-surface);
            border: 1px solid var(--arc-border-subtle);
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
