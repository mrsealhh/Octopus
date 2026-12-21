using AwAUI.UI;

namespace Octopus.App.Account;

/// <summary>Supported sign-in modes in <see cref="AwAccountSignInOverlay"/>.</summary>
public enum AwAccountSignInMethod
{
    BrowserOAuth,
    EmailToken,
}

/// <summary>Request payload emitted when the user submits sign-in credentials or initiates OAuth.</summary>
public sealed record AwAccountSignInRequest(
    AwAccountSignInMethod Method,
    string ServerUrl,
    bool AutoEnableRelay,
    string? CustomAccessKey = null,
    string? Email = null,
    string? Token = null);

/// <summary>Resolved signed-in account profile returned upon successful authentication.</summary>
public sealed record AwAccountSignInResult(
    string DisplayName,
    string Email,
    string ServerUrl,
    bool RelayEnabled = true);

/// <summary>Registers Arc-aligned static CSS for Account, Sign-In, Menu, and QR Pairing views.</summary>
public static class AwAccountStyles
{
    public const string SourceName = "octopus:account/styles.css";

    private static int s_registered;

    public static string Css => """
        .octo-account-card {
            display: flex;
            flex-direction: column;
            gap: 14px;
            padding: 20px 22px;
            width: 416px;
            max-width: 94vw;
            border-radius: 12px;
            background-color: var(--arc-surface);
            border: 1px solid var(--arc-border);
            box-shadow: 0 24px 64px rgba(0, 0, 0, 0.58);
            color: var(--arc-foreground);
            font-family: var(--arc-font-body);
            outline: none;
            box-sizing: border-box;
        }

        .octo-account-header-icon {
            display: inline-flex;
            align-items: center;
            justify-content: center;
            width: 38px;
            height: 38px;
            border-radius: 10px;
            background-color: var(--arc-surface-muted);
            border: 1px solid var(--arc-border-subtle);
            color: var(--arc-accent-strong);
            flex-shrink: 0;
        }

        .octo-account-mode-bar {
            display: flex;
            flex-direction: row;
            gap: 4px;
            padding: 3px;
            border-radius: var(--arc-radius-control, 8px);
            background-color: var(--arc-surface-muted);
            border: 1px solid var(--arc-border-subtle);
        }

        .octo-account-mode-tab {
            display: flex;
            flex-direction: row;
            align-items: center;
            justify-content: center;
            flex: 1;
            gap: 6px;
            padding: 6px 10px;
            border-radius: 6px;
            font-size: var(--arc-type-xs, 12px);
            font-weight: 500;
            color: var(--arc-text-secondary);
            background-color: transparent;
            cursor: pointer;
            transition: background-color 120ms ease, color 120ms ease;
        }

        .octo-account-mode-tab:hover {
            color: var(--arc-foreground);
        }

        .octo-account-mode-tab.active {
            background-color: var(--arc-background);
            color: var(--arc-foreground);
            font-weight: 600;
            border: 1px solid var(--arc-border-subtle);
        }

        .octo-account-menu {
            display: flex;
            flex-direction: column;
            gap: 8px;
            padding: 12px;
            width: 280px;
            border-radius: var(--arc-radius-panel, 12px);
            background-color: var(--arc-background);
            border: 1px solid var(--arc-border);
            box-shadow: 0 12px 32px #00000038;
            color: var(--arc-foreground);
            font-family: var(--arc-font-body);
            box-sizing: border-box;
        }

        .octo-account-menu-header {
            display: flex;
            flex-direction: row;
            align-items: center;
            gap: 10px;
            padding: 2px 2px 4px 2px;
        }

        .octo-account-menu-divider {
            height: 1px;
            width: 100%;
            background-color: var(--arc-border-subtle);
        }

        .octo-account-menu-list {
            display: flex;
            flex-direction: column;
            gap: 2px;
        }

        .octo-account-menu-item {
            display: flex;
            flex-direction: row;
            align-items: center;
            gap: 8px;
            width: 100%;
            padding: 7px 9px;
            border-radius: var(--arc-radius-control, 7px);
            color: var(--arc-foreground);
            font-size: var(--arc-type-sm, 12.5px);
            cursor: pointer;
            transition: background-color 120ms ease, color 120ms ease;
            box-sizing: border-box;
        }

        .octo-account-menu-item-label {
            flex: 1;
            min-width: 0;
            overflow: hidden;
            text-overflow: ellipsis;
            white-space: nowrap;
        }

        .octo-account-menu-item-meta {
            font-size: 11px;
            color: var(--arc-text-muted);
            flex-shrink: 0;
        }

        .octo-account-menu-item:hover {
            background-color: var(--arc-surface-muted);
        }

        .octo-account-menu-item.danger {
            color: var(--arc-danger);
        }

        .octo-account-menu-item.danger:hover {
            background-color: var(--arc-danger-subtle);
        }

        .octo-account-qr-panel {
            display: flex;
            flex-direction: column;
            gap: 16px;
            padding: 20px;
            border-radius: var(--arc-radius-panel, 12px);
            background-color: var(--arc-background);
            border: 1px solid var(--arc-border);
            box-shadow: 0 14px 40px #00000034;
            color: var(--arc-foreground);
            font-family: var(--arc-font-body);
            box-sizing: border-box;
        }

        .octo-account-qr-frame {
            display: flex;
            flex-direction: column;
            align-items: center;
            gap: 8px;
            padding: 12px;
            border-radius: var(--arc-radius-control, 10px);
            background-color: var(--arc-surface);
            border: 1px solid var(--arc-border-subtle);
            flex-shrink: 0;
        }

        .octo-account-qr-countdown {
            display: inline-flex;
            flex-direction: row;
            align-items: center;
            gap: 5px;
            padding: 2px 8px;
            border-radius: 999px;
            background-color: var(--arc-surface-muted);
            border: 1px solid var(--arc-border-subtle);
            font-family: var(--arc-font-mono);
            font-size: 11px;
            color: var(--arc-text-secondary);
        }

        .octo-account-qr-link-box {
            display: flex;
            flex-direction: column;
            gap: 6px;
            padding: 10px 12px;
            border-radius: var(--arc-radius-control, 8px);
            background-color: var(--arc-surface-muted);
            border: 1px solid var(--arc-border-subtle);
        }

        .octo-account-code-box {
            display: flex;
            flex-direction: column;
            align-items: center;
            gap: 8px;
            padding: 16px;
            border-radius: var(--arc-radius-control, 8px);
            background-color: var(--arc-surface-muted);
            border: 1px solid var(--arc-border-subtle);
        }

        .octo-account-code-digits {
            font-family: var(--arc-font-mono);
            font-size: 24px;
            font-weight: 700;
            letter-spacing: 3px;
            color: var(--arc-foreground);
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
