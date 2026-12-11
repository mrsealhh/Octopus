using Avalonia.Input;
using Octopus.App.Composition;
using Octopus.App.Localization;
using Octopus.Core.Settings;
using Octopus.Storage;
using TKCode.Arc;

namespace Octopus.App.AgentGui;

/// <summary>Result of classifying an Enter key press in a multi-line chat composer.</summary>
public enum ComposerEnterAction
{
    /// <summary>Not a send gesture (let the TextBox handle it, e.g. insert a newline).</summary>
    None,
    /// <summary>Send (or queue when a turn is active) the current message.</summary>
    Send,
    /// <summary>Interrupt the active turn and send immediately.</summary>
    SendNow,
}

/// <summary>
/// Centralizes send/newline key classification and hint formatting across all chat composers so
/// switching between <c>Enter</c> and <c>Ctrl+Enter</c>/<c>⌘+Enter</c> behaves consistently everywhere.
/// </summary>
public static class ComposerSendShortcut
{
    public static string ResolveMode(ISettingsStore? settings = null)
    {
        var store = settings ?? AppHost.TryGetExisting<ISettingsStore>();
        return ComposerSendShortcuts.Normalize(store?.Current.ComposerSendShortcut);
    }

    public static ComposerEnterAction ClassifyEnter(
        Key key,
        KeyModifiers modifiers,
        string? mode,
        bool? isMacOs = null,
        bool supportsSendNow = true)
    {
        if (key != Key.Enter)
        {
            return ComposerEnterAction.None;
        }

        // Ignore Alt+Enter so system / editor alt-combos never accidentally send.
        if (modifiers.HasFlag(KeyModifiers.Alt))
        {
            return ComposerEnterAction.None;
        }

        var mac = isMacOs ?? OperatingSystem.IsMacOS();
        var normalized = ComposerSendShortcuts.Normalize(mode);
        var hasShift = modifiers.HasFlag(KeyModifiers.Shift);

        if (normalized == ComposerSendShortcuts.ModEnter)
        {
            // On macOS, accept both Cmd+Enter (platform native) and Ctrl+Enter (requested cross-platform habit).
            var hasSendMod = mac
                ? modifiers.HasFlag(KeyModifiers.Meta) || modifiers.HasFlag(KeyModifiers.Control)
                : modifiers.HasFlag(KeyModifiers.Control) && !modifiers.HasFlag(KeyModifiers.Meta);

            if (!hasSendMod)
            {
                return ComposerEnterAction.None;
            }

            return hasShift
                ? (supportsSendNow ? ComposerEnterAction.SendNow : ComposerEnterAction.None)
                : ComposerEnterAction.Send;
        }

        // Default mode: Enter sends, Shift+Enter inserts a newline, Cmd/Ctrl+Enter sends immediately.
        if (hasShift)
        {
            return ComposerEnterAction.None;
        }

        var sendNowMod = mac ? KeyModifiers.Meta : KeyModifiers.Control;
        if (modifiers.HasFlag(sendNowMod))
        {
            return supportsSendNow ? ComposerEnterAction.SendNow : ComposerEnterAction.None;
        }

        return modifiers == KeyModifiers.None ? ComposerEnterAction.Send : ComposerEnterAction.None;
    }

    public static string SendKeyDisplay(string? mode = null, bool? isMacOs = null)
    {
        var normalized = ComposerSendShortcuts.Normalize(mode);
        if (normalized != ComposerSendShortcuts.ModEnter)
        {
            return "Enter";
        }
        return (isMacOs ?? OperatingSystem.IsMacOS()) ? "⌘+Enter" : "Ctrl+Enter";
    }

    public static string SendKeyCompact(string? mode = null, bool? isMacOs = null)
    {
        var normalized = ComposerSendShortcuts.Normalize(mode);
        if (normalized != ComposerSendShortcuts.ModEnter)
        {
            return "Enter";
        }
        return (isMacOs ?? OperatingSystem.IsMacOS()) ? "⌘↵" : "Ctrl+↵";
    }

    public static string SendNowKeyCompact(string? mode = null, bool? isMacOs = null)
    {
        var mac = isMacOs ?? OperatingSystem.IsMacOS();
        var normalized = ComposerSendShortcuts.Normalize(mode);
        if (normalized == ComposerSendShortcuts.ModEnter)
        {
            return mac ? "⇧⌘↵" : "Ctrl+Shift+↵";
        }
        return mac ? "⌘↵" : "Ctrl+↵";
    }

    public static string FormatComposerPlaceholder(string agentName, string? mode = null, bool? isMacOs = null)
    {
        var normalized = ComposerSendShortcuts.Normalize(mode);
        return normalized == ComposerSendShortcuts.ModEnter
            ? AppLangResources.Format(AppLangResourceKind.AgentGuiComposerPlaceholderModEnter, agentName, SendKeyDisplay(normalized, isMacOs))
            : AppLangResources.Format(AppLangResourceKind.AgentGuiComposerPlaceholder, agentName);
    }

    public static string FormatComposerHint(string? mode = null, bool? isMacOs = null)
    {
        var normalized = ComposerSendShortcuts.Normalize(mode);
        return normalized == ComposerSendShortcuts.ModEnter
            ? AppLangResources.Format(AppLangResourceKind.AgentGuiComposerHintModEnter, SendKeyCompact(normalized, isMacOs))
            : AppLangResources.Get(AppLangResourceKind.AgentGuiComposerHint);
    }

    public static string FormatSendNowTooltip(string? mode = null, bool? isMacOs = null) =>
        AppLangResources.Format(AppLangResourceKind.AgentGuiSendNowTip, SendNowKeyCompact(mode, isMacOs));

    public static string FormatQueuePromptTooltip(string? mode = null, bool? isMacOs = null) =>
        AppLangResources.Format(AppLangResourceKind.AgentGuiQueuePromptTipWithKey, SendKeyDisplay(mode, isMacOs));

    public static IReadOnlyList<SelectOption> BuildSettingsOptions(bool? isMacOs = null)
    {
        var mac = isMacOs ?? OperatingSystem.IsMacOS();
        var modLabel = mac ? "⌘+Enter / Ctrl+Enter" : "Ctrl+Enter";
        return
        [
            new SelectOption(ComposerSendShortcuts.Enter, AppLangResources.Get(AppLangResourceKind.SettingsComposerSendEnterOption)),
            new SelectOption(ComposerSendShortcuts.ModEnter, AppLangResources.Format(AppLangResourceKind.SettingsComposerSendModEnterOption, modLabel)),
        ];
    }
}
