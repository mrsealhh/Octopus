using Octopus.App.Localization;
using Octopus.App.Plugins;
using Octopus.App.Shell.Keymap;

namespace Octopus.App.Settings.Shortcuts;

/// <summary>One shortcut: what it does and the key combinations that trigger it (alternatives), each as a list of keys.</summary>
public sealed record ShortcutEntry(string Title, IReadOnlyList<IReadOnlyList<string>> Combos);

/// <summary>Metadata for a shortcut row displayed on the Shortcuts settings page.</summary>
public sealed record ShortcutDescriptor(
    AppCommand? Command,
    Func<string> GetTitle,
    Func<IAppKeymap, IReadOnlyList<IReadOnlyList<string>>> GetCombos,
    bool IsEditable);

/// <summary>The shortcuts of the app (design/03 §5), read from the platform's keymap.</summary>
public static class ShortcutCatalog
{
    public static IReadOnlyList<ShortcutDescriptor> Descriptors { get; } =
    [
        Editable(AppCommand.ToggleSidebar, () => AppLangResources.Get(AppLangResourceKind.SettingsKeyToggleSidebar)),
        Editable(AppCommand.ToggleRightPanel, () => AppLangResources.Get(AppLangResourceKind.SettingsKeyToggleRightPanel)),
        Editable(AppCommand.NewBot, () => ShortcutText.NewBotTitle),
        Editable(AppCommand.SplitRight, () => AppLangResources.Get(AppLangResourceKind.SettingsKeySplitRight)),
        Editable(AppCommand.NewTerminal, () => AppLangResources.Get(AppLangResourceKind.SettingsKeyNewTerminal)),
        Editable(AppCommand.NewDefaultAgent, () => AppLangResources.Get(AppLangResourceKind.SettingsKeyNewDefaultAgent)),
        Editable(AppCommand.CloseTab, () => AppLangResources.Get(AppLangResourceKind.SettingsKeyCloseTab)),
        new(null, () => AppLangResources.Get(AppLangResourceKind.SettingsKeyGotoTab), GotoTab, IsEditable: false),
        Editable(AppCommand.PreviousTab, () => ShortcutText.PreviousTabTitle),
        Editable(AppCommand.NextTab, () => ShortcutText.NextTabTitle),
        Editable(AppCommand.QuickOpen, () => Shell.QuickJump.QuickJumpText.Get("快速跳转", "Quick Open")),
        Editable(AppCommand.CommandPalette, () => Shell.QuickJump.QuickJumpText.Get("命令面板", "Command Palette")),
        Editable(AppCommand.OpenSettings, () => AppLangResources.Get(AppLangResourceKind.SettingsKeyOpenSettings)),
        Editable(AppCommand.TogglePluginMarketplace, () => AppLangResources.Get(AppLangResourceKind.SettingsKeyTogglePluginMarketplace)),
        ReadOnly(AppCommand.FindInTerminal, () => AppLangResources.Get(AppLangResourceKind.SettingsKeyFindInTerminal)),
        ReadOnly(AppCommand.EditorFind, () => PluginText.Get("编辑器内查找", "Find in editor")),
        ReadOnly(AppCommand.EditorReplace, () => PluginText.Get("编辑器内替换", "Replace in editor")),
        ReadOnly(AppCommand.EditorGoToLine, () => PluginText.Get("跳转到行", "Go to line")),
        ReadOnly(AppCommand.EditorAddNextOccurrence, () => PluginText.Get("多光标：选中下一个相同词", "Multi-cursor: add next match")),
        ReadOnly(AppCommand.EditorSelectAllOccurrences, () => PluginText.Get("多光标：选中所有相同词", "Multi-cursor: select all matches")),
        ReadOnly(AppCommand.EditorInlineAi, () => AppLangResources.Get(AppLangResourceKind.InlineAiShortcutTitle)),
    ];

    public static IReadOnlyList<ShortcutEntry> For(IAppKeymap keymap) =>
        [.. Descriptors.Select(d => new ShortcutEntry(d.GetTitle(), d.GetCombos(keymap)))];

    public static string TitleOf(AppCommand command)
    {
        if (command is >= AppCommand.Tab1 and <= AppCommand.Tab9)
        {
            return ShortcutText.TabNumberTitle(command - AppCommand.Tab1 + 1);
        }
        foreach (var descriptor in Descriptors)
        {
            if (descriptor.Command == command)
            {
                return descriptor.GetTitle();
            }
        }
        return command.ToString();
    }

    private static ShortcutDescriptor Editable(AppCommand command, Func<string> getTitle) =>
        new(command, getTitle, k => k.Combos(command), IsEditable: true);

    private static ShortcutDescriptor ReadOnly(AppCommand command, Func<string> getTitle) =>
        new(command, getTitle, k => k.Combos(command), IsEditable: false);

    /// <summary>Tab 1 to 9 share modifiers: shown once, as the first tab's keys with the last one widened to "1–9".</summary>
    private static IReadOnlyList<IReadOnlyList<string>> GotoTab(IAppKeymap keymap) =>
        [.. keymap.Combos(AppCommand.Tab1).Select(c => (IReadOnlyList<string>)[.. c.SkipLast(1), "1–9"])];
}
