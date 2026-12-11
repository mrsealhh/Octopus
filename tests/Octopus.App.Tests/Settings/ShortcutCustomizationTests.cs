using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Threading;
using Octopus.App.AgentGui;
using Octopus.App.Settings.Shortcuts;
using Octopus.App.Shell.Keymap;
using Octopus.Core.Settings;
using Octopus.Platform;
using Octopus.Storage;
using Xunit;

namespace Octopus.App.Tests.Settings;

public sealed class ShortcutCustomizationTests
{
    public ShortcutCustomizationTests() => SettingsTestSupport.Reset();

    [Fact]
    public void Defaults_preserve_quick_open_and_command_palette_when_not_overridden()
    {
        var settings = new InMemorySettingsStore();
        using var mac = new MacAppKeymap(settings);
        using var win = new DefaultAppKeymap(settings);

        Assert.Equal("⌘P", mac.Hint(AppCommand.QuickOpen));
        Assert.Equal("⇧⌘P", mac.Hint(AppCommand.CommandPalette));
        Assert.Equal("Ctrl+P", win.Hint(AppCommand.QuickOpen));
        Assert.Equal("Ctrl+Shift+P", win.Hint(AppCommand.CommandPalette));

        Assert.Equal(AppCommand.QuickOpen, mac.Match(KeyDown(Key.P, KeyModifiers.Meta)));
        Assert.Equal(AppCommand.CommandPalette, mac.Match(KeyDown(Key.P, KeyModifiers.Meta | KeyModifiers.Shift)));
        Assert.Equal(AppCommand.QuickOpen, win.Match(KeyDown(Key.P, KeyModifiers.Control)));
        Assert.Equal(AppCommand.CommandPalette, win.Match(KeyDown(Key.P, KeyModifiers.Control | KeyModifiers.Shift)));
    }

    [Fact]
    public void Overriding_shortcut_matches_custom_gesture_instead_of_default_and_updates_hints_and_combos()
    {
        var settings = new InMemorySettingsStore();
        using var keymap = new MacAppKeymap(settings);
        using var vm = new ShortcutsViewModel(keymap, settings);

        var sidebarItem = vm.ItemFor(AppCommand.ToggleSidebar);
        vm.BeginCapture(sidebarItem);
        Assert.True(keymap.IsCaptureSuspended);

        Assert.True(vm.HandleCapturedKey(Key.K, KeyModifiers.Meta | KeyModifiers.Alt));
        Assert.False(keymap.IsCaptureSuspended);

        Assert.Null(keymap.Match(KeyDown(Key.B, KeyModifiers.Meta)));
        Assert.Equal(AppCommand.ToggleSidebar, keymap.Match(KeyDown(Key.K, KeyModifiers.Meta | KeyModifiers.Alt)));
        Assert.Equal("⌥⌘K", keymap.Hint(AppCommand.ToggleSidebar));
        Assert.Equal([["⌘", "⌥", "K"]], keymap.Combos(AppCommand.ToggleSidebar));
        Assert.True(keymap.IsOverridden(AppCommand.ToggleSidebar));
        Assert.True(sidebarItem.IsModified);
        Assert.True(vm.HasAnyOverride);
        Assert.Equal("Alt+Meta+K", settings.Current.ShortcutOverrides["ToggleSidebar"]);

        // Non-overridden shortcuts retain their defaults.
        Assert.Equal("⌘P", keymap.Hint(AppCommand.QuickOpen));
        Assert.Equal(AppCommand.QuickOpen, keymap.Match(KeyDown(Key.P, KeyModifiers.Meta)));
    }

    [Fact]
    public void Clearing_shortcut_disables_matching_and_clears_hint_and_combos()
    {
        var settings = new InMemorySettingsStore();
        using var keymap = new DefaultAppKeymap(settings);
        using var vm = new ShortcutsViewModel(keymap, settings);

        var quickOpenItem = vm.ItemFor(AppCommand.QuickOpen);
        vm.ClearShortcutCommand.Execute(quickOpenItem);

        Assert.Null(keymap.Match(KeyDown(Key.P, KeyModifiers.Control)));
        Assert.Equal("", keymap.Hint(AppCommand.QuickOpen));
        Assert.Empty(keymap.Combos(AppCommand.QuickOpen));
        Assert.True(keymap.IsOverridden(AppCommand.QuickOpen));
        Assert.Equal("", settings.Current.ShortcutOverrides["QuickOpen"]);

        Assert.True(quickOpenItem.IsCleared);
        Assert.True(quickOpenItem.IsModified);
        Assert.False(quickOpenItem.CanClear);
        Assert.True(quickOpenItem.CanReset);
    }

    [Fact]
    public void Conflict_detection_warns_and_supports_cancel_and_replace()
    {
        var settings = new InMemorySettingsStore();
        using var keymap = new MacAppKeymap(settings);
        using var vm = new ShortcutsViewModel(keymap, settings);

        var sidebarItem = vm.ItemFor(AppCommand.ToggleSidebar);
        var newTerminalItem = vm.ItemFor(AppCommand.NewTerminal);

        // Capturing ⌘T (currently bound to NewTerminal) triggers conflict warning without mutating settings.
        vm.BeginCapture(sidebarItem);
        Assert.True(vm.HandleCapturedKey(Key.T, KeyModifiers.Meta));

        Assert.True(sidebarItem.HasConflict);
        Assert.True(vm.HasPendingConflict);
        Assert.Contains(newTerminalItem.Title, sidebarItem.ConflictMessage);
        Assert.Equal("⌘B", keymap.Hint(AppCommand.ToggleSidebar));
        Assert.Equal("⌘T", keymap.Hint(AppCommand.NewTerminal));
        Assert.Empty(settings.Current.ShortcutOverrides);

        // Cancelling keeps existing bindings untouched.
        sidebarItem.ResolveConflictCancelCommand.Execute(null);
        Assert.False(sidebarItem.HasConflict);
        Assert.False(vm.HasPendingConflict);
        Assert.Equal("⌘B", keymap.Hint(AppCommand.ToggleSidebar));
        Assert.Equal("⌘T", keymap.Hint(AppCommand.NewTerminal));

        // Re-capturing ⌘T and choosing Replace reassigns ToggleSidebar and clears NewTerminal.
        vm.BeginCapture(sidebarItem);
        Assert.True(vm.HandleCapturedKey(Key.T, KeyModifiers.Meta));
        Assert.True(sidebarItem.HasConflict);

        sidebarItem.ResolveConflictReplaceCommand.Execute(null);
        Assert.False(sidebarItem.HasConflict);
        Assert.False(vm.HasPendingConflict);
        Assert.Equal(AppCommand.ToggleSidebar, keymap.Match(KeyDown(Key.T, KeyModifiers.Meta)));
        Assert.Equal("⌘T", keymap.Hint(AppCommand.ToggleSidebar));
        Assert.Equal("", keymap.Hint(AppCommand.NewTerminal));
        Assert.True(newTerminalItem.IsCleared);
        Assert.Equal("", settings.Current.ShortcutOverrides["NewTerminal"]);
        Assert.Empty(keymap.FindConflicts(new KeyGesture(Key.T, KeyModifiers.Meta), excluding: AppCommand.ToggleSidebar));
    }

    [Fact]
    public void Reset_single_and_reset_all_restore_defaults()
    {
        var settings = new InMemorySettingsStore();
        using var keymap = new DefaultAppKeymap(settings);
        using var vm = new ShortcutsViewModel(keymap, settings);

        var sidebarItem = vm.ItemFor(AppCommand.ToggleSidebar);
        var commandPaletteItem = vm.ItemFor(AppCommand.CommandPalette);

        vm.BeginCapture(sidebarItem);
        vm.HandleCapturedKey(Key.K, KeyModifiers.Control | KeyModifiers.Alt);
        vm.ClearShortcutCommand.Execute(commandPaletteItem);

        Assert.True(vm.HasAnyOverride);
        Assert.Equal("Ctrl+Alt+K", keymap.Hint(AppCommand.ToggleSidebar));
        Assert.Equal("", keymap.Hint(AppCommand.CommandPalette));

        // Reset single restores ToggleSidebar while leaving CommandPalette cleared.
        sidebarItem.ResetCommand.Execute(null);
        Assert.False(sidebarItem.IsModified);
        Assert.Equal("Ctrl+B", keymap.Hint(AppCommand.ToggleSidebar));
        Assert.Equal(AppCommand.ToggleSidebar, keymap.Match(KeyDown(Key.B, KeyModifiers.Control)));
        Assert.Equal("", keymap.Hint(AppCommand.CommandPalette));
        Assert.True(vm.HasAnyOverride);

        // Reset all restores every shortcut to defaults.
        vm.ResetAllShortcutsCommand.Execute(null);
        Assert.False(vm.HasAnyOverride);
        Assert.Empty(settings.Current.ShortcutOverrides);
        Assert.Equal("Ctrl+Shift+P", keymap.Hint(AppCommand.CommandPalette));
        Assert.Equal(AppCommand.CommandPalette, keymap.Match(KeyDown(Key.P, KeyModifiers.Control | KeyModifiers.Shift)));
    }

    [Fact]
    public void Overrides_persist_across_JsonSettingsStore_reload_and_rebind_new_keymap()
    {
        using var paths = new TempPaths();
        using (var store = new JsonSettingsStore(paths))
        {
            using var keymap = new MacAppKeymap(store);
            using var vm = new ShortcutsViewModel(keymap, store);

            var quickOpenItem = vm.ItemFor(AppCommand.QuickOpen);
            vm.BeginCapture(quickOpenItem);
            Assert.True(vm.HandleCapturedKey(Key.O, KeyModifiers.Meta | KeyModifiers.Shift));

            var closeTabItem = vm.ItemFor(AppCommand.CloseTab);
            vm.ClearShortcutCommand.Execute(closeTabItem);

            store.Flush();
        }

        using (var reloaded = new JsonSettingsStore(paths))
        {
            reloaded.Load();
            using var keymap = new MacAppKeymap(reloaded);

            Assert.Equal("Shift+Meta+O", reloaded.Current.ShortcutOverrides["QuickOpen"]);
            Assert.Equal("", reloaded.Current.ShortcutOverrides["CloseTab"]);

            Assert.Null(keymap.Match(KeyDown(Key.P, KeyModifiers.Meta)));
            Assert.Equal(AppCommand.QuickOpen, keymap.Match(KeyDown(Key.O, KeyModifiers.Meta | KeyModifiers.Shift)));
            Assert.Equal("⇧⌘O", keymap.Hint(AppCommand.QuickOpen));

            Assert.Null(keymap.Match(KeyDown(Key.W, KeyModifiers.Meta)));
            Assert.Equal("", keymap.Hint(AppCommand.CloseTab));
            Assert.Empty(keymap.Combos(AppCommand.CloseTab));
        }
    }

    [AvaloniaFact]
    public void ShortcutsPageView_captures_key_gestures_ignores_bare_keys_and_cancels_on_escape()
    {
        var settings = new InMemorySettingsStore();
        using var keymap = new MacAppKeymap(settings);
        using var vm = new ShortcutsViewModel(keymap, settings);

        var page = new ShortcutsPageView { DataContext = vm };
        var window = new Window { Width = 1000, Height = 800, Content = page };
        try
        {
            window.Show();
            Dispatcher.UIThread.RunJobs();

            var item = vm.ItemFor(AppCommand.CommandPalette);
            item.BeginCaptureCommand.Execute(null);
            Dispatcher.UIThread.RunJobs();

            Assert.True(vm.IsCapturing);
            Assert.True(keymap.IsCaptureSuspended);

            // Bare letter key does not bind and keeps capture open with validation hint.
            window.KeyPressQwerty(PhysicalKey.K, RawInputModifiers.None);
            Dispatcher.UIThread.RunJobs();
            Assert.True(vm.IsCapturing);
            Assert.True(item.HasValidationHint);

            // Escape cancels capture and releases suspension.
            window.KeyPressQwerty(PhysicalKey.Escape, RawInputModifiers.None);
            Dispatcher.UIThread.RunJobs();
            Assert.False(vm.IsCapturing);
            Assert.False(keymap.IsCaptureSuspended);
            Assert.Equal("⇧⌘P", keymap.Hint(AppCommand.CommandPalette));

            // Capturing a valid combo updates the binding and closes capture.
            item.BeginCaptureCommand.Execute(null);
            Dispatcher.UIThread.RunJobs();
            window.KeyPressQwerty(PhysicalKey.K, RawInputModifiers.Meta | RawInputModifiers.Shift);
            Dispatcher.UIThread.RunJobs();

            Assert.False(vm.IsCapturing);
            Assert.False(keymap.IsCaptureSuspended);
            Assert.Equal("⇧⌘K", keymap.Hint(AppCommand.CommandPalette));
            Assert.Equal(AppCommand.CommandPalette, keymap.Match(KeyDown(Key.K, KeyModifiers.Meta | KeyModifiers.Shift)));
        }
        finally
        {
            window.Close();
        }
    }

    [Fact]
    public void Composer_send_shortcut_classifies_enter_newline_and_send_now_across_platforms()
    {
        // Default mode (Enter sends, Shift+Enter newline, Ctrl/Cmd+Enter sends immediately).
        Assert.Equal(ComposerEnterAction.Send, ComposerSendShortcut.ClassifyEnter(Key.Enter, KeyModifiers.None, ComposerSendShortcuts.Enter, isMacOs: false));
        Assert.Equal(ComposerEnterAction.None, ComposerSendShortcut.ClassifyEnter(Key.Enter, KeyModifiers.Shift, ComposerSendShortcuts.Enter, isMacOs: false));
        Assert.Equal(ComposerEnterAction.SendNow, ComposerSendShortcut.ClassifyEnter(Key.Enter, KeyModifiers.Control, ComposerSendShortcuts.Enter, isMacOs: false));
        Assert.Equal(ComposerEnterAction.SendNow, ComposerSendShortcut.ClassifyEnter(Key.Enter, KeyModifiers.Meta, ComposerSendShortcuts.Enter, isMacOs: true));
        Assert.Equal(ComposerEnterAction.None, ComposerSendShortcut.ClassifyEnter(Key.Enter, KeyModifiers.Alt, ComposerSendShortcuts.Enter, isMacOs: false));

        // ModEnter mode (Ctrl/Cmd+Enter sends, Enter & Shift+Enter newline, Shift+Ctrl/Cmd+Enter sends immediately).
        Assert.Equal(ComposerEnterAction.None, ComposerSendShortcut.ClassifyEnter(Key.Enter, KeyModifiers.None, ComposerSendShortcuts.ModEnter, isMacOs: false));
        Assert.Equal(ComposerEnterAction.None, ComposerSendShortcut.ClassifyEnter(Key.Enter, KeyModifiers.Shift, ComposerSendShortcuts.ModEnter, isMacOs: false));
        Assert.Equal(ComposerEnterAction.Send, ComposerSendShortcut.ClassifyEnter(Key.Enter, KeyModifiers.Control, ComposerSendShortcuts.ModEnter, isMacOs: false));
        Assert.Equal(ComposerEnterAction.SendNow, ComposerSendShortcut.ClassifyEnter(Key.Enter, KeyModifiers.Control | KeyModifiers.Shift, ComposerSendShortcuts.ModEnter, isMacOs: false));
        Assert.Equal(ComposerEnterAction.None, ComposerSendShortcut.ClassifyEnter(Key.Enter, KeyModifiers.Control | KeyModifiers.Shift, ComposerSendShortcuts.ModEnter, isMacOs: false, supportsSendNow: false));

        // On macOS, ModEnter accepts both Cmd+Enter and Ctrl+Enter.
        Assert.Equal(ComposerEnterAction.Send, ComposerSendShortcut.ClassifyEnter(Key.Enter, KeyModifiers.Meta, ComposerSendShortcuts.ModEnter, isMacOs: true));
        Assert.Equal(ComposerEnterAction.Send, ComposerSendShortcut.ClassifyEnter(Key.Enter, KeyModifiers.Control, ComposerSendShortcuts.ModEnter, isMacOs: true));
        Assert.Equal(ComposerEnterAction.SendNow, ComposerSendShortcut.ClassifyEnter(Key.Enter, KeyModifiers.Meta | KeyModifiers.Shift, ComposerSendShortcuts.ModEnter, isMacOs: true));
        Assert.Equal(ComposerEnterAction.None, ComposerSendShortcut.ClassifyEnter(Key.Enter, KeyModifiers.None, ComposerSendShortcuts.ModEnter, isMacOs: true));
    }

    [Fact]
    public void ShortcutsViewModel_persists_and_resets_composer_send_shortcut()
    {
        var settings = new InMemorySettingsStore();
        using var keymap = new DefaultAppKeymap(settings);
        using var vm = new ShortcutsViewModel(keymap, settings);

        Assert.Equal(ComposerSendShortcuts.Enter, vm.ComposerSendShortcutMode);
        Assert.False(vm.HasAnyOverride);
        Assert.Equal(2, vm.ComposerSendShortcutOptions.Count);

        vm.ComposerSendShortcutMode = ComposerSendShortcuts.ModEnter;

        Assert.Equal(ComposerSendShortcuts.ModEnter, settings.Current.ComposerSendShortcut);
        Assert.Equal(ComposerSendShortcuts.ModEnter, vm.ComposerSendShortcutMode);
        Assert.True(vm.HasAnyOverride);

        vm.ResetAllShortcuts();

        Assert.Equal(ComposerSendShortcuts.Enter, settings.Current.ComposerSendShortcut);
        Assert.Equal(ComposerSendShortcuts.Enter, vm.ComposerSendShortcutMode);
        Assert.False(vm.HasAnyOverride);
    }

    private static KeyEventArgs KeyDown(Key key, KeyModifiers modifiers) =>
        new() { RoutedEvent = InputElement.KeyDownEvent, Key = key, KeyModifiers = modifiers };

    private sealed class TempPaths : IAppPaths, IDisposable
    {
        private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("octopus-shortcut-tests-");
        public string DataDirectory => Path.Combine(_root.FullName, "data");
        public string CacheDirectory => Path.Combine(_root.FullName, "cache");
        public void Dispose() => _root.Delete(true);
    }
}
