using System.Collections.ObjectModel;
using Avalonia.Input;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Octopus.App.AgentGui;
using Octopus.App.Common;
using Octopus.App.Shell.Keymap;
using Octopus.Core.Settings;
using Octopus.Storage;
using TKCode.Arc;
using TKCode.Arc.Localization;

namespace Octopus.App.Settings.Shortcuts;

/// <summary>The shortcuts page: displays, customizes, checks conflicts for, clears, and resets platform shortcuts.</summary>
public sealed partial class ShortcutsViewModel : ObservableObject, IDisposable
{
    private readonly IAppKeymap _keymap;
    private readonly ISettingsStore? _settings;
    private (ShortcutItemViewModel Item, KeyGesture Gesture, IReadOnlyList<AppCommand> Conflicts)? _pendingConflict;
    private bool _disposed;

    [ObservableProperty]
    private IReadOnlyList<ShortcutEntry> _entries;

    [ObservableProperty]
    private bool _hasAnyOverride;

    [ObservableProperty]
    private ShortcutItemViewModel? _capturingItem;

    [ObservableProperty]
    private IReadOnlyList<SelectOption> _composerSendShortcutOptions;

    public ShortcutsViewModel(IAppKeymap keymap, ISettingsStore? settings = null)
    {
        _keymap = keymap;
        _settings = settings;
        _entries = ShortcutCatalog.For(keymap);
        _composerSendShortcutOptions = ComposerSendShortcut.BuildSettingsOptions();
        foreach (var descriptor in ShortcutCatalog.Descriptors)
        {
            Items.Add(new ShortcutItemViewModel(descriptor, this));
        }
        RefreshItems();
        ArcLanguage.Changed += OnLanguageChanged;
        _keymap.Changed += OnKeymapChanged;
        _settings?.Changed += OnSettingsChanged;
    }

    public string ComposerSendShortcutMode
    {
        get => ComposerSendShortcuts.Normalize(_settings?.Current.ComposerSendShortcut);
        set
        {
            var normalized = ComposerSendShortcuts.Normalize(value);
            if (_settings is null || string.Equals(_settings.Current.ComposerSendShortcut, normalized, StringComparison.Ordinal))
            {
                return;
            }
            _settings.Update(s => s.ComposerSendShortcut = normalized);
            RefreshItems();
        }
    }

    public ObservableCollection<ShortcutItemViewModel> Items { get; } = [];

    public bool IsCapturing => CapturingItem is not null;
    public bool HasPendingConflict => _pendingConflict is not null;

    public string ResetAllLabel => ShortcutText.ResetAll;
    public string HelperSubtitle => ShortcutText.ClickToCustomizeHint;

    public event EventHandler? CaptureStarted;

    public ShortcutItemViewModel ItemFor(AppCommand command) =>
        Items.First(i => i.Command == command);

    public void BeginCapture(ShortcutItemViewModel item)
    {
        if (!item.IsEditable)
        {
            return;
        }
        ClearAllConflicts();
        if (CapturingItem is not null && !ReferenceEquals(CapturingItem, item))
        {
            CapturingItem.ValidationHint = null;
            CapturingItem.IsCapturing = false;
        }
        item.ValidationHint = null;
        item.IsCapturing = true;
        CapturingItem = item;
        _keymap.IsCaptureSuspended = true;
        OnPropertyChanged(nameof(IsCapturing));
        CaptureStarted?.Invoke(this, EventArgs.Empty);
    }

    public void CancelCapture()
    {
        if (CapturingItem is { } current)
        {
            current.ValidationHint = null;
            current.IsCapturing = false;
            CapturingItem = null;
        }
        _keymap.IsCaptureSuspended = false;
        OnPropertyChanged(nameof(IsCapturing));
    }

    /// <summary>
    /// Handles a key press while capturing a shortcut. Returns true when capture completed or cancelled.
    /// Modifier-only keys and invalid bare keys keep capture open.
    /// </summary>
    public bool HandleCapturedKey(Key key, KeyModifiers modifiers)
    {
        if (CapturingItem is not { Command: { } command } item)
        {
            return false;
        }

        var normalizedModifiers = ShortcutGesture.NormalizeModifiers(modifiers);
        if (!ShortcutGesture.IsBindableKeyPress(key, normalizedModifiers, out var isCancelKey, out var needsModifier))
        {
            if (isCancelKey)
            {
                CancelCapture();
                return true;
            }
            if (needsModifier)
            {
                item.ValidationHint = ShortcutText.NeedModifier;
            }
            return false;
        }

        item.ValidationHint = null;
        var gesture = new KeyGesture(key, normalizedModifiers);
        return AssignOrDetectConflict(item, command, gesture);
    }

    public bool AssignOrDetectConflict(ShortcutItemViewModel item, AppCommand command, KeyGesture gesture)
    {
        ClearAllConflicts();
        CancelCapture();

        var existing = _keymap.GetGestures(command);
        if (existing.Count == 1 && ShortcutGesture.Equals(existing[0], gesture))
        {
            return true;
        }

        var conflicts = _keymap.FindConflicts(gesture, excluding: command);
        if (conflicts.Count > 0)
        {
            var names = string.Join(", ", conflicts.Select(ShortcutCatalog.TitleOf));
            var message = ShortcutText.ConflictMessage(_keymap.FormatHint(gesture), names);
            _pendingConflict = (item, gesture, conflicts);
            item.SetConflict(message);
            OnPropertyChanged(nameof(HasPendingConflict));
            return true;
        }

        ApplyGestureOverride(command, gesture);
        return true;
    }

    [RelayCommand]
    public void ResolveConflictReplace(ShortcutItemViewModel? item = null)
    {
        if (_pendingConflict is not { } pending)
        {
            return;
        }
        if (item is not null && !ReferenceEquals(item, pending.Item))
        {
            return;
        }
        if (pending.Item.Command is not { } command)
        {
            ResolveConflictCancel(item);
            return;
        }

        _pendingConflict = null;
        pending.Item.ClearConflict();
        OnPropertyChanged(nameof(HasPendingConflict));

        _settings?.Update(s =>
        {
            s.ShortcutOverrides ??= [with(StringComparer.Ordinal)];
            foreach (var conflict in pending.Conflicts)
            {
                if (!_keymap.IsHintOnly(conflict))
                {
                    s.ShortcutOverrides[conflict.ToString()] = "";
                }
            }
            SetOverrideInMap(s.ShortcutOverrides, command, pending.Gesture);
        });
        RefreshItems();
    }

    [RelayCommand]
    public void ResolveConflictCancel(ShortcutItemViewModel? item = null)
    {
        if (_pendingConflict is not { } pending)
        {
            return;
        }
        if (item is not null && !ReferenceEquals(item, pending.Item))
        {
            return;
        }
        _pendingConflict = null;
        pending.Item.ClearConflict();
        OnPropertyChanged(nameof(HasPendingConflict));
    }

    [RelayCommand]
    public void ClearShortcut(ShortcutItemViewModel? item)
    {
        if (item?.Command is not { } command || !item.IsEditable)
        {
            return;
        }
        CancelCapture();
        ClearAllConflicts();
        _settings?.Update(s =>
        {
            s.ShortcutOverrides ??= [with(StringComparer.Ordinal)];
            s.ShortcutOverrides[command.ToString()] = "";
        });
        RefreshItems();
    }

    [RelayCommand]
    public void ResetShortcut(ShortcutItemViewModel? item)
    {
        if (item?.Command is not { } command || !item.IsEditable)
        {
            return;
        }
        CancelCapture();
        ClearAllConflicts();
        _settings?.Update(s =>
        {
            s.ShortcutOverrides?.Remove(command.ToString());
            RemoveCaseInsensitiveKeys(s.ShortcutOverrides, command.ToString());
        });
        RefreshItems();
    }

    [RelayCommand]
    public void ResetAllShortcuts()
    {
        CancelCapture();
        ClearAllConflicts();
        _settings?.Update(s =>
        {
            s.ShortcutOverrides = [];
            s.ComposerSendShortcut = ComposerSendShortcuts.Enter;
        });
        RefreshItems();
    }

    private void ApplyGestureOverride(AppCommand command, KeyGesture gesture)
    {
        _settings?.Update(s =>
        {
            s.ShortcutOverrides ??= [with(StringComparer.Ordinal)];
            SetOverrideInMap(s.ShortcutOverrides, command, gesture);
        });
        RefreshItems();
    }

    private void SetOverrideInMap(Dictionary<string, string> map, AppCommand command, KeyGesture gesture)
    {
        var key = command.ToString();
        RemoveCaseInsensitiveKeys(map, key);
        var defaults = _keymap.GetDefaultGestures(command);
        if (defaults.Count == 1 && ShortcutGesture.Equals(defaults[0], gesture))
        {
            map.Remove(key);
        }
        else
        {
            map[key] = ShortcutGesture.FormatCanonical(gesture);
        }
    }

    private static void RemoveCaseInsensitiveKeys(Dictionary<string, string>? map, string key)
    {
        if (map is null || map.Count == 0)
        {
            return;
        }
        foreach (var existing in map.Keys.Where(k => string.Equals(k, key, StringComparison.OrdinalIgnoreCase)).ToList())
        {
            map.Remove(existing);
        }
    }

    private void ClearAllConflicts()
    {
        if (_pendingConflict is { } pending)
        {
            pending.Item.ClearConflict();
            _pendingConflict = null;
            OnPropertyChanged(nameof(HasPendingConflict));
        }
    }

    private void RefreshItems()
    {
        Entries = ShortcutCatalog.For(_keymap);
        var anyOverride = false;
        foreach (var item in Items)
        {
            item.RefreshFrom(_keymap);
            if (item.IsModified)
            {
                anyOverride = true;
            }
        }
        HasAnyOverride = anyOverride || ComposerSendShortcutMode != ComposerSendShortcuts.Enter;
        OnPropertyChanged(nameof(ComposerSendShortcutMode));
        OnPropertyChanged(nameof(ResetAllLabel));
        OnPropertyChanged(nameof(HelperSubtitle));
    }

    private void OnLanguageChanged(object? sender, LanguageChangedEventArgs e) =>
        UiContext.Run(() =>
        {
            if (_disposed) return;
            ComposerSendShortcutOptions = ComposerSendShortcut.BuildSettingsOptions();
            RefreshItems();
            if (_pendingConflict is { } pending)
            {
                var names = string.Join(", ", pending.Conflicts.Select(ShortcutCatalog.TitleOf));
                pending.Item.SetConflict(ShortcutText.ConflictMessage(_keymap.FormatHint(pending.Gesture), names));
            }
        });

    private void OnKeymapChanged(object? sender, EventArgs e) =>
        UiContext.Run(() =>
        {
            if (_disposed) return;
            RefreshItems();
        });

    private void OnSettingsChanged(object? sender, EventArgs e) =>
        UiContext.Run(() =>
        {
            if (_disposed) return;
            RefreshItems();
        });

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }
        _disposed = true;
        CancelCapture();
        ArcLanguage.Changed -= OnLanguageChanged;
        _keymap.Changed -= OnKeymapChanged;
        _settings?.Changed -= OnSettingsChanged;
    }
}
