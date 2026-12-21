using AwAUI.Platform;
using AwAUI.UI;
using Octopus.Storage;

namespace Octopus.App.Shell;

public enum AwShellShortcutCommand
{
    None,
    OpenQuickJump,
    OpenQuickJumpCommands,
    ToggleSettings,
    ToggleLeftSidebar,
    ToggleRightPanel,
    NewTab,
    NewDefaultAgent,
    CloseActiveTab,
    SplitWorkspaceRight,
    PreviousTab,
    NextTab,
    Tab1,
    Tab2,
    Tab3,
    Tab4,
    Tab5,
    Tab6,
    Tab7,
    Tab8,
    Tab9,
    TogglePluginMarketplace,
    NewBot,
    Escape,
}

public enum AwShellOverlayKind
{
    None,
    BotModal,
    SignInOverlay,
    QuickJumpPalette,
    LayoutCustomizer,
    PluginPopover,
    AccountMenu,
    DeviceSwitcher,
    Launcher,
    QrPairing,
    Settings,
}

/// <summary>Parsed physical key + modifier mask for a global workbench shortcut.</summary>
public readonly record struct AwShellKeyGesture(PhysicalKey Key, KeyModifiers Modifiers);

/// <summary>
/// Action callbacks invoked by <see cref="AwShellKeyboardDispatcher"/> when a global workbench shortcut matches.
/// </summary>
public sealed class AwShellShortcutActions
{
    public Action? OpenQuickJump { get; init; }

    public Action? OpenQuickJumpCommands { get; init; }

    public Action? ToggleSettings { get; init; }

    public Action? ToggleLeftSidebar { get; init; }

    public Action? ToggleRightPanel { get; init; }

    public Action? NewTab { get; init; }

    public Action? NewDefaultAgent { get; init; }

    public Action? CloseActiveTab { get; init; }

    public Action? SplitWorkspaceRight { get; init; }

    public Action? PreviousTab { get; init; }

    public Action? NextTab { get; init; }

    public Action<int>? SelectTab { get; init; }

    public Action? TogglePluginMarketplace { get; init; }

    public Action? NewBot { get; init; }

    public Func<bool>? DismissTopmostOverlay { get; init; }
}

/// <summary>
/// Snapshot of active shell overlay states used by <see cref="AwShellKeyboardDispatcher.ResolveTopmostOverlay"/>
/// to enforce the deterministic Escape dismissal priority stack.
/// </summary>
public readonly record struct AwShellOverlaySnapshot(
    bool HasActiveBotModal = false,
    bool IsSignInOverlayOpen = false,
    bool IsQuickJumpOpen = false,
    bool IsLayoutCustomizerOpen = false,
    bool IsAccountMenuOpen = false,
    bool IsDeviceSwitcherOpen = false,
    bool IsLauncherOpen = false,
    bool IsQrPairingOpen = false,
    bool IsSettingsOpen = false,
    bool IsPluginPopoverOpen = false);

/// <summary>
/// Global keyboard shortcut resolver and dispatcher for <see cref="OctopusAwShell"/>.
/// Supports live <see cref="Octopus.Core.Settings.AppSettingsModel.ShortcutOverrides"/>, uses the OS primary
/// modifier (<see cref="KeyModifiers.Meta"/> on macOS, <see cref="KeyModifiers.Control"/> on Windows/Linux),
/// and enforces strict Escape overlay dismissal priority.
/// </summary>
public static class AwShellKeyboardDispatcher
{
    private const KeyModifiers SupportedModifiers =
        KeyModifiers.Shift | KeyModifiers.Control | KeyModifiers.Alt | KeyModifiers.Meta;

    public static AwShellShortcutCommand ResolveCommand(KeyEvent keyEvent, bool? useMacConventions = null) =>
        ResolveCommand(keyEvent, (IReadOnlyDictionary<string, string>?)null, useMacConventions);

    public static AwShellShortcutCommand ResolveCommand(
        KeyEvent keyEvent,
        ISettingsStore? settings,
        bool? useMacConventions = null) =>
        ResolveCommand(keyEvent, settings?.Current.ShortcutOverrides, useMacConventions);

    public static AwShellShortcutCommand ResolveCommand(
        KeyEvent keyEvent,
        Func<IReadOnlyDictionary<string, string>?>? shortcutOverridesProvider,
        bool? useMacConventions = null) =>
        ResolveCommand(keyEvent, shortcutOverridesProvider?.Invoke(), useMacConventions);

    public static AwShellShortcutCommand ResolveCommand(
        KeyEvent keyEvent,
        IReadOnlyDictionary<string, string>? shortcutOverrides,
        bool? useMacConventions = null)
    {
        ArgumentNullException.ThrowIfNull(keyEvent);
        if (keyEvent.DefaultPrevented || keyEvent.IsRepeat)
        {
            return AwShellShortcutCommand.None;
        }

        return ResolveCommand(keyEvent.PhysicalKey, keyEvent.Key, keyEvent.Modifiers, shortcutOverrides, useMacConventions);
    }

    public static AwShellShortcutCommand ResolveCommand(
        PhysicalKey physicalKey,
        string? key,
        KeyModifiers modifiers,
        bool? useMacConventions = null) =>
        ResolveCommand(physicalKey, key, modifiers, (IReadOnlyDictionary<string, string>?)null, useMacConventions);

    public static AwShellShortcutCommand ResolveCommand(
        PhysicalKey physicalKey,
        string? key,
        KeyModifiers modifiers,
        ISettingsStore? settings,
        bool? useMacConventions = null) =>
        ResolveCommand(physicalKey, key, modifiers, settings?.Current.ShortcutOverrides, useMacConventions);

    public static AwShellShortcutCommand ResolveCommand(
        PhysicalKey physicalKey,
        string? key,
        KeyModifiers modifiers,
        Func<IReadOnlyDictionary<string, string>?>? shortcutOverridesProvider,
        bool? useMacConventions = null) =>
        ResolveCommand(physicalKey, key, modifiers, shortcutOverridesProvider?.Invoke(), useMacConventions);

    public static AwShellShortcutCommand ResolveCommand(
        PhysicalKey physicalKey,
        string? key,
        KeyModifiers modifiers,
        IReadOnlyDictionary<string, string>? shortcutOverrides,
        bool? useMacConventions = null)
    {
        if ((modifiers & KeyModifiers.AltGraph) != KeyModifiers.None)
        {
            return AwShellShortcutCommand.None;
        }

        var isMac = useMacConventions ?? Shortcuts.UseMacConventions;
        var effectiveKey = ResolveEffectiveKey(physicalKey, key);
        var normalizedModifiers = modifiers & SupportedModifiers;

        if (effectiveKey == PhysicalKey.Escape
            && (normalizedModifiers & (KeyModifiers.Control | KeyModifiers.Alt | KeyModifiers.Meta)) == KeyModifiers.None)
        {
            return AwShellShortcutCommand.Escape;
        }

        HashSet<AwShellShortcutCommand>? overriddenCommands = null;
        if (shortcutOverrides is { Count: > 0 })
        {
            foreach (var entry in shortcutOverrides)
            {
                if (!TryMapCommandId(entry.Key, out var mappedCommand))
                {
                    continue;
                }

                overriddenCommands ??= [];
                overriddenCommands.Add(mappedCommand);

                if (!string.IsNullOrWhiteSpace(entry.Value)
                    && MatchesGestureList(entry.Value, effectiveKey, normalizedModifiers, isMac))
                {
                    return mappedCommand;
                }
            }
        }

        var defaultCommand = ResolveDefaultCommand(effectiveKey, normalizedModifiers, isMac);
        if (defaultCommand != AwShellShortcutCommand.None
            && overriddenCommands is not null
            && overriddenCommands.Contains(defaultCommand))
        {
            return AwShellShortcutCommand.None;
        }

        return defaultCommand;
    }

    /// <summary>
    /// Parses a single shortcut gesture string (e.g. <c>"Cmd+K"</c>, <c>"Ctrl+Shift+P"</c>,
    /// <c>"⌘⇧E"</c>, <c>"Mod+N"</c>, <c>"Ctrl+PageUp"</c>) into a normalized <see cref="AwShellKeyGesture"/>.
    /// </summary>
    public static bool TryParseGesture(string? text, bool useMacConventions, out AwShellKeyGesture gesture)
    {
        gesture = default;
        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }

        var raw = text.Trim();
        var modifiers = KeyModifiers.None;

        // Compact macOS symbol notation without '+' (e.g. "⌘P", "⌘⇧E", "⌘⌥T", "⌃PageUp").
        if (!raw.Contains('+', StringComparison.Ordinal))
        {
            var index = 0;
            while (index < raw.Length && TryParseModifierSymbol(raw[index], useMacConventions, out var symMod))
            {
                modifiers |= symMod;
                index++;
            }

            if (index > 0)
            {
                var keyPart = raw[index..].Trim();
                if (TryParseKeyToken(keyPart, out var symKey))
                {
                    gesture = new AwShellKeyGesture(symKey, modifiers);
                    return true;
                }

                return false;
            }
        }

        var tokens = SplitGestureTokens(raw);
        if (tokens.Count == 0)
        {
            return false;
        }

        for (var i = 0; i < tokens.Count - 1; i++)
        {
            if (!TryParseModifierToken(tokens[i], useMacConventions, out var mod))
            {
                return false;
            }

            modifiers |= mod;
        }

        if (!TryParseKeyToken(tokens[^1], out var parsedKey))
        {
            return false;
        }

        gesture = new AwShellKeyGesture(parsedKey, modifiers);
        return true;
    }

    /// <summary>Maps a settings override command ID (from <c>ShortcutOverrides</c> or <c>AppCommand</c>) to a shell shortcut command.</summary>
    public static bool TryMapCommandId(string? commandId, out AwShellShortcutCommand command)
    {
        command = AwShellShortcutCommand.None;
        if (string.IsNullOrWhiteSpace(commandId))
        {
            return false;
        }

        command = commandId.Trim().ToLowerInvariant() switch
        {
            "quickjump" or "quickopen" or "openquickjump" => AwShellShortcutCommand.OpenQuickJump,
            "commandpalette" or "openquickjumpcommands" => AwShellShortcutCommand.OpenQuickJumpCommands,
            "opensettings" or "togglesettings" => AwShellShortcutCommand.ToggleSettings,
            "togglesidebar" or "toggleleftsidebar" => AwShellShortcutCommand.ToggleLeftSidebar,
            "togglerightpanel" => AwShellShortcutCommand.ToggleRightPanel,
            "newterminal" or "newtab" => AwShellShortcutCommand.NewTab,
            "launchdefaultagent" or "newdefaultagent" => AwShellShortcutCommand.NewDefaultAgent,
            "closetab" or "closeactivetab" => AwShellShortcutCommand.CloseActiveTab,
            "splitright" or "splitworkspaceright" => AwShellShortcutCommand.SplitWorkspaceRight,
            "previoustab" => AwShellShortcutCommand.PreviousTab,
            "nexttab" => AwShellShortcutCommand.NextTab,
            "tab1" => AwShellShortcutCommand.Tab1,
            "tab2" => AwShellShortcutCommand.Tab2,
            "tab3" => AwShellShortcutCommand.Tab3,
            "tab4" => AwShellShortcutCommand.Tab4,
            "tab5" => AwShellShortcutCommand.Tab5,
            "tab6" => AwShellShortcutCommand.Tab6,
            "tab7" => AwShellShortcutCommand.Tab7,
            "tab8" => AwShellShortcutCommand.Tab8,
            "tab9" => AwShellShortcutCommand.Tab9,
            "togglepluginmarketplace" => AwShellShortcutCommand.TogglePluginMarketplace,
            "newbot" => AwShellShortcutCommand.NewBot,
            _ => AwShellShortcutCommand.None,
        };

        return command != AwShellShortcutCommand.None;
    }

    /// <summary>
    /// Returns the topmost open overlay according to the strict Escape priority order:
    /// BotModal → SignInOverlay → QuickJumpPalette → LayoutCustomizer → PluginPopover → AccountMenu →
    /// DeviceSwitcher → Launcher → QrPairing → Settings.
    /// </summary>
    public static AwShellOverlayKind ResolveTopmostOverlay(in AwShellOverlaySnapshot snapshot)
    {
        if (snapshot.HasActiveBotModal) return AwShellOverlayKind.BotModal;
        if (snapshot.IsSignInOverlayOpen) return AwShellOverlayKind.SignInOverlay;
        if (snapshot.IsQuickJumpOpen) return AwShellOverlayKind.QuickJumpPalette;
        if (snapshot.IsLayoutCustomizerOpen) return AwShellOverlayKind.LayoutCustomizer;
        if (snapshot.IsPluginPopoverOpen) return AwShellOverlayKind.PluginPopover;
        if (snapshot.IsAccountMenuOpen) return AwShellOverlayKind.AccountMenu;
        if (snapshot.IsDeviceSwitcherOpen) return AwShellOverlayKind.DeviceSwitcher;
        if (snapshot.IsLauncherOpen) return AwShellOverlayKind.Launcher;
        if (snapshot.IsQrPairingOpen) return AwShellOverlayKind.QrPairing;
        if (snapshot.IsSettingsOpen) return AwShellOverlayKind.Settings;
        return AwShellOverlayKind.None;
    }

    public static bool Dispatch(KeyEvent keyEvent, AwShellShortcutActions actions, bool? useMacConventions = null) =>
        Dispatch(keyEvent, actions, (IReadOnlyDictionary<string, string>?)null, useMacConventions);

    public static bool Dispatch(
        KeyEvent keyEvent,
        AwShellShortcutActions actions,
        ISettingsStore? settings,
        bool? useMacConventions = null) =>
        Dispatch(keyEvent, actions, settings?.Current.ShortcutOverrides, useMacConventions);

    public static bool Dispatch(
        KeyEvent keyEvent,
        AwShellShortcutActions actions,
        Func<IReadOnlyDictionary<string, string>?>? shortcutOverridesProvider,
        bool? useMacConventions = null) =>
        Dispatch(keyEvent, actions, shortcutOverridesProvider?.Invoke(), useMacConventions);

    public static bool Dispatch(
        KeyEvent keyEvent,
        AwShellShortcutActions actions,
        IReadOnlyDictionary<string, string>? shortcutOverrides,
        bool? useMacConventions = null)
    {
        ArgumentNullException.ThrowIfNull(keyEvent);
        ArgumentNullException.ThrowIfNull(actions);

        var command = ResolveCommand(keyEvent, shortcutOverrides, useMacConventions);
        if (!Execute(command, actions))
        {
            return false;
        }

        keyEvent.PreventDefault();
        keyEvent.StopPropagation();
        return true;
    }

    public static bool Dispatch(
        PhysicalKey physicalKey,
        string? key,
        KeyModifiers modifiers,
        AwShellShortcutActions actions,
        bool? useMacConventions = null) =>
        Dispatch(physicalKey, key, modifiers, actions, (IReadOnlyDictionary<string, string>?)null, useMacConventions);

    public static bool Dispatch(
        PhysicalKey physicalKey,
        string? key,
        KeyModifiers modifiers,
        AwShellShortcutActions actions,
        ISettingsStore? settings,
        bool? useMacConventions = null) =>
        Dispatch(physicalKey, key, modifiers, actions, settings?.Current.ShortcutOverrides, useMacConventions);

    public static bool Dispatch(
        PhysicalKey physicalKey,
        string? key,
        KeyModifiers modifiers,
        AwShellShortcutActions actions,
        Func<IReadOnlyDictionary<string, string>?>? shortcutOverridesProvider,
        bool? useMacConventions = null) =>
        Dispatch(physicalKey, key, modifiers, actions, shortcutOverridesProvider?.Invoke(), useMacConventions);

    public static bool Dispatch(
        PhysicalKey physicalKey,
        string? key,
        KeyModifiers modifiers,
        AwShellShortcutActions actions,
        IReadOnlyDictionary<string, string>? shortcutOverrides,
        bool? useMacConventions = null)
    {
        ArgumentNullException.ThrowIfNull(actions);
        var command = ResolveCommand(physicalKey, key, modifiers, shortcutOverrides, useMacConventions);
        return Execute(command, actions);
    }

    public static bool Execute(AwShellShortcutCommand command, AwShellShortcutActions actions)
    {
        ArgumentNullException.ThrowIfNull(actions);
        switch (command)
        {
            case AwShellShortcutCommand.OpenQuickJump:
                if (actions.OpenQuickJump is null) return false;
                actions.OpenQuickJump();
                return true;

            case AwShellShortcutCommand.OpenQuickJumpCommands:
                if (actions.OpenQuickJumpCommands is null) return false;
                actions.OpenQuickJumpCommands();
                return true;

            case AwShellShortcutCommand.ToggleSettings:
                if (actions.ToggleSettings is null) return false;
                actions.ToggleSettings();
                return true;

            case AwShellShortcutCommand.ToggleLeftSidebar:
                if (actions.ToggleLeftSidebar is null) return false;
                actions.ToggleLeftSidebar();
                return true;

            case AwShellShortcutCommand.ToggleRightPanel:
                if (actions.ToggleRightPanel is null) return false;
                actions.ToggleRightPanel();
                return true;

            case AwShellShortcutCommand.NewTab:
                if (actions.NewTab is null) return false;
                actions.NewTab();
                return true;

            case AwShellShortcutCommand.NewDefaultAgent:
                if (actions.NewDefaultAgent is null) return false;
                actions.NewDefaultAgent();
                return true;

            case AwShellShortcutCommand.CloseActiveTab:
                if (actions.CloseActiveTab is null) return false;
                actions.CloseActiveTab();
                return true;

            case AwShellShortcutCommand.SplitWorkspaceRight:
                if (actions.SplitWorkspaceRight is null) return false;
                actions.SplitWorkspaceRight();
                return true;

            case AwShellShortcutCommand.PreviousTab:
                if (actions.PreviousTab is null) return false;
                actions.PreviousTab();
                return true;

            case AwShellShortcutCommand.NextTab:
                if (actions.NextTab is null) return false;
                actions.NextTab();
                return true;

            case AwShellShortcutCommand.Tab1:
            case AwShellShortcutCommand.Tab2:
            case AwShellShortcutCommand.Tab3:
            case AwShellShortcutCommand.Tab4:
            case AwShellShortcutCommand.Tab5:
            case AwShellShortcutCommand.Tab6:
            case AwShellShortcutCommand.Tab7:
            case AwShellShortcutCommand.Tab8:
            case AwShellShortcutCommand.Tab9:
                if (actions.SelectTab is null) return false;
                actions.SelectTab((command - AwShellShortcutCommand.Tab1) + 1);
                return true;

            case AwShellShortcutCommand.TogglePluginMarketplace:
                if (actions.TogglePluginMarketplace is null) return false;
                actions.TogglePluginMarketplace();
                return true;

            case AwShellShortcutCommand.NewBot:
                if (actions.NewBot is null) return false;
                actions.NewBot();
                return true;

            case AwShellShortcutCommand.Escape:
                return actions.DismissTopmostOverlay?.Invoke() ?? false;

            default:
                return false;
        }
    }

    private static AwShellShortcutCommand ResolveDefaultCommand(
        PhysicalKey effectiveKey,
        KeyModifiers modifiers,
        bool isMac)
    {
        // Cross-platform Ctrl+PageUp / Ctrl+PageDown tab cycling works on all OSes.
        if (modifiers == KeyModifiers.Control)
        {
            if (effectiveKey == PhysicalKey.PageUp)
            {
                return AwShellShortcutCommand.PreviousTab;
            }

            if (effectiveKey == PhysicalKey.PageDown)
            {
                return AwShellShortcutCommand.NextTab;
            }
        }

        var primary = isMac ? KeyModifiers.Meta : KeyModifiers.Control;
        var disallowed = isMac ? KeyModifiers.Control : KeyModifiers.Meta;
        if ((modifiers & primary) == KeyModifiers.None || (modifiers & disallowed) != KeyModifiers.None)
        {
            return AwShellShortcutCommand.None;
        }

        var hasShift = (modifiers & KeyModifiers.Shift) != KeyModifiers.None;
        var hasAlt = (modifiers & KeyModifiers.Alt) != KeyModifiers.None;

        switch (effectiveKey)
        {
            case PhysicalKey.KeyP:
                if (hasAlt)
                {
                    return AwShellShortcutCommand.None;
                }

                return hasShift ? AwShellShortcutCommand.OpenQuickJumpCommands : AwShellShortcutCommand.OpenQuickJump;

            case PhysicalKey.Comma:
                return !hasShift && !hasAlt ? AwShellShortcutCommand.ToggleSettings : AwShellShortcutCommand.None;

            case PhysicalKey.KeyB:
                return hasShift || hasAlt ? AwShellShortcutCommand.ToggleRightPanel : AwShellShortcutCommand.ToggleLeftSidebar;

            case PhysicalKey.KeyE:
                return hasShift && !hasAlt ? AwShellShortcutCommand.ToggleRightPanel : AwShellShortcutCommand.None;

            case PhysicalKey.KeyT:
                if (!hasShift && !hasAlt)
                {
                    return AwShellShortcutCommand.NewTab;
                }

                return !hasShift && hasAlt ? AwShellShortcutCommand.NewDefaultAgent : AwShellShortcutCommand.None;

            case PhysicalKey.KeyN:
                return !hasShift && !hasAlt ? AwShellShortcutCommand.NewDefaultAgent : AwShellShortcutCommand.None;

            case PhysicalKey.KeyW:
                return !hasShift && !hasAlt ? AwShellShortcutCommand.CloseActiveTab : AwShellShortcutCommand.None;

            case PhysicalKey.Backslash:
                return !hasShift && !hasAlt ? AwShellShortcutCommand.SplitWorkspaceRight : AwShellShortcutCommand.None;

            case PhysicalKey.BracketLeft:
                return hasShift && !hasAlt ? AwShellShortcutCommand.PreviousTab : AwShellShortcutCommand.None;

            case PhysicalKey.BracketRight:
                return hasShift && !hasAlt ? AwShellShortcutCommand.NextTab : AwShellShortcutCommand.None;

            case PhysicalKey.KeyX:
                return hasShift && !hasAlt ? AwShellShortcutCommand.TogglePluginMarketplace : AwShellShortcutCommand.None;

            case >= PhysicalKey.Digit1 and <= PhysicalKey.Digit9:
                return !hasShift && !hasAlt
                    ? AwShellShortcutCommand.Tab1 + (effectiveKey - PhysicalKey.Digit1)
                    : AwShellShortcutCommand.None;

            default:
                return AwShellShortcutCommand.None;
        }
    }

    private static bool MatchesGestureList(
        string text,
        PhysicalKey effectiveKey,
        KeyModifiers normalizedModifiers,
        bool isMac)
    {
        var parts = text.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        for (var i = 0; i < parts.Length; i++)
        {
            if (TryParseGesture(parts[i], isMac, out var parsed)
                && parsed.Key == effectiveKey
                && parsed.Modifiers == normalizedModifiers)
            {
                return true;
            }
        }

        return false;
    }

    private static PhysicalKey ResolveEffectiveKey(PhysicalKey physicalKey, string? key)
    {
        var shortcutKey = Shortcuts.ShortcutKey(physicalKey, key);
        if (shortcutKey != PhysicalKey.Unknown)
        {
            return shortcutKey;
        }

        return TryParseKeyToken(key, out var parsed) ? parsed : PhysicalKey.Unknown;
    }

    private static List<string> SplitGestureTokens(string raw)
    {
        var tokens = new List<string>(4);
        var start = 0;
        for (var i = 0; i < raw.Length; i++)
        {
            if (raw[i] != '+')
            {
                continue;
            }

            var segment = raw[start..i].Trim();
            if (segment.Length > 0)
            {
                tokens.Add(segment);
            }

            start = i + 1;
        }

        if (start < raw.Length)
        {
            var tail = raw[start..].Trim();
            if (tail.Length > 0)
            {
                tokens.Add(tail);
            }
        }
        else if (raw.EndsWith('+'))
        {
            tokens.Add("+");
        }

        return tokens;
    }

    private static bool TryParseModifierSymbol(char ch, bool useMacConventions, out KeyModifiers modifier)
    {
        var primary = useMacConventions ? KeyModifiers.Meta : KeyModifiers.Control;
        modifier = ch switch
        {
            '⌃' => KeyModifiers.Control,
            '⌥' => KeyModifiers.Alt,
            '⇧' => KeyModifiers.Shift,
            '⌘' => primary,
            _ => KeyModifiers.None,
        };
        return modifier != KeyModifiers.None;
    }

    private static bool TryParseModifierToken(string token, bool useMacConventions, out KeyModifiers modifier)
    {
        var primary = useMacConventions ? KeyModifiers.Meta : KeyModifiers.Control;
        modifier = token.Trim().ToLowerInvariant() switch
        {
            "mod" or "cmd" or "command" or "⌘" => primary,
            "ctrl" or "control" or "⌃" => KeyModifiers.Control,
            "alt" or "opt" or "option" or "⌥" => KeyModifiers.Alt,
            "shift" or "⇧" => KeyModifiers.Shift,
            "meta" or "super" or "win" or "windows" => KeyModifiers.Meta,
            _ => KeyModifiers.None,
        };
        return modifier != KeyModifiers.None;
    }

    private static bool TryParseKeyToken(string? token, out PhysicalKey key)
    {
        key = PhysicalKey.Unknown;
        if (string.IsNullOrWhiteSpace(token))
        {
            return false;
        }

        var trimmed = token.Trim();
        if (trimmed.Length == 1)
        {
            var ch = trimmed[0];
            if (ch is >= 'a' and <= 'z')
            {
                key = (PhysicalKey)((int)PhysicalKey.KeyA + (ch - 'a'));
                return true;
            }

            if (ch is >= 'A' and <= 'Z')
            {
                key = (PhysicalKey)((int)PhysicalKey.KeyA + (ch - 'A'));
                return true;
            }

            if (ch is >= '0' and <= '9')
            {
                key = (PhysicalKey)((int)PhysicalKey.Digit0 + (ch - '0'));
                return true;
            }

            key = ch switch
            {
                ',' => PhysicalKey.Comma,
                '.' => PhysicalKey.Period,
                '-' => PhysicalKey.Minus,
                '=' or '+' => PhysicalKey.Equal,
                '/' => PhysicalKey.Slash,
                ';' => PhysicalKey.Semicolon,
                '\'' => PhysicalKey.Quote,
                '`' => PhysicalKey.Backquote,
                '\\' or '|' => PhysicalKey.Backslash,
                '[' or '{' => PhysicalKey.BracketLeft,
                ']' or '}' => PhysicalKey.BracketRight,
                _ => PhysicalKey.Unknown,
            };
            return key != PhysicalKey.Unknown;
        }

        var lower = trimmed.ToLowerInvariant();
        if (lower.Length == 4 && lower.StartsWith("key", StringComparison.Ordinal) && lower[3] is >= 'a' and <= 'z')
        {
            key = (PhysicalKey)((int)PhysicalKey.KeyA + (lower[3] - 'a'));
            return true;
        }

        if (lower.Length == 6 && lower.StartsWith("digit", StringComparison.Ordinal) && lower[5] is >= '0' and <= '9')
        {
            key = (PhysicalKey)((int)PhysicalKey.Digit0 + (lower[5] - '0'));
            return true;
        }

        if (lower.Length == 2 && lower[0] == 'd' && lower[1] is >= '0' and <= '9')
        {
            key = (PhysicalKey)((int)PhysicalKey.Digit0 + (lower[1] - '0'));
            return true;
        }

        key = lower switch
        {
            "esc" or "escape" => PhysicalKey.Escape,
            "enter" or "return" => PhysicalKey.Enter,
            "tab" => PhysicalKey.Tab,
            "space" or "spacebar" => PhysicalKey.Space,
            "backspace" or "back" => PhysicalKey.Backspace,
            "del" or "delete" => PhysicalKey.Delete,
            "ins" or "insert" => PhysicalKey.Insert,
            "home" => PhysicalKey.Home,
            "end" => PhysicalKey.End,
            "pgup" or "pageup" => PhysicalKey.PageUp,
            "pgdn" or "pagedown" => PhysicalKey.PageDown,
            "left" or "arrowleft" => PhysicalKey.ArrowLeft,
            "right" or "arrowright" => PhysicalKey.ArrowRight,
            "up" or "arrowup" => PhysicalKey.ArrowUp,
            "down" or "arrowdown" => PhysicalKey.ArrowDown,
            "comma" or "oemcomma" => PhysicalKey.Comma,
            "period" or "oemperiod" => PhysicalKey.Period,
            "minus" or "oemminus" => PhysicalKey.Minus,
            "equal" or "plus" or "oemplus" => PhysicalKey.Equal,
            "slash" or "oemquestion" => PhysicalKey.Slash,
            "semicolon" or "oemsemicolon" => PhysicalKey.Semicolon,
            "quote" or "oemquotes" => PhysicalKey.Quote,
            "backquote" or "tilde" or "oemtilde" => PhysicalKey.Backquote,
            "backslash" or "oembackslash" or "oempipe" => PhysicalKey.Backslash,
            "bracketleft" or "oemopenbrackets" => PhysicalKey.BracketLeft,
            "bracketright" or "oemclosebrackets" => PhysicalKey.BracketRight,
            "f1" => PhysicalKey.F1,
            "f2" => PhysicalKey.F2,
            "f3" => PhysicalKey.F3,
            "f4" => PhysicalKey.F4,
            "f5" => PhysicalKey.F5,
            "f6" => PhysicalKey.F6,
            "f7" => PhysicalKey.F7,
            "f8" => PhysicalKey.F8,
            "f9" => PhysicalKey.F9,
            "f10" => PhysicalKey.F10,
            "f11" => PhysicalKey.F11,
            "f12" => PhysicalKey.F12,
            "f13" => PhysicalKey.F13,
            "f14" => PhysicalKey.F14,
            "f15" => PhysicalKey.F15,
            "f16" => PhysicalKey.F16,
            "f17" => PhysicalKey.F17,
            "f18" => PhysicalKey.F18,
            "f19" => PhysicalKey.F19,
            "f20" => PhysicalKey.F20,
            "f21" => PhysicalKey.F21,
            "f22" => PhysicalKey.F22,
            "f23" => PhysicalKey.F23,
            "f24" => PhysicalKey.F24,
            _ => PhysicalKey.Unknown,
        };

        return key != PhysicalKey.Unknown;
    }
}
