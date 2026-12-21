using AwAUI.UI;

namespace Octopus.App.Prompts;

/// <summary>Registers Arc-aligned static CSS styles for floating prompt pills (CoWork and Star prompts).</summary>
public static class AwPromptStyles
{
    public const string SourceName = "octopus:prompts/styles.css";

    private static int s_registered;

    public static string Css => """
        .octo-prompt-host {
            display: flex;
            flex-direction: column;
            align-items: flex-end;
            gap: 6px;
            font-family: var(--arc-font-body);
            outline: none;
        }

        .octo-prompt-pill {
            display: flex;
            flex-direction: row;
            align-items: center;
            gap: 10px;
            padding: 8px 10px 8px 12px;
            border-radius: 999px;
            background-color: var(--arc-background);
            border: 1px solid var(--arc-border);
            box-shadow: 0 8px 24px #00000030;
            color: var(--arc-foreground);
            box-sizing: border-box;
        }

        .octo-prompt-pill.notice {
            padding: 8px 14px;
        }

        .octo-prompt-icon {
            display: inline-flex;
            align-items: center;
            justify-content: center;
            width: 26px;
            height: 26px;
            border-radius: 999px;
            background-color: var(--arc-accent-subtle);
            color: var(--arc-accent-strong);
            flex-shrink: 0;
        }

        .octo-prompt-icon.star {
            background-color: var(--arc-warning-subtle);
            color: var(--arc-warning);
        }

        .octo-prompt-icon.success {
            background-color: var(--arc-accent-subtle);
            color: var(--arc-success);
        }

        .octo-prompt-menu {
            display: flex;
            flex-direction: row;
            align-items: center;
            gap: 4px;
            padding: 4px 6px;
            border-radius: var(--arc-radius-panel, 10px);
            background-color: var(--arc-background);
            border: 1px solid var(--arc-border);
            box-shadow: 0 8px 24px #00000030;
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
