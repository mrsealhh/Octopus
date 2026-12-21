using System.ComponentModel;
using AwA.Arc;
using AwA.Arc.Mobile;
using AwAUI.UI;
using Octopus.Core.Terminals;
using Octopus.Mobile.Common;
using Octopus.Mobile.Localization;
using Octopus.Mobile.Platform;
using Octopus.Mobile.Remote;
using Octopus.Mobile.Shell;
using Octopus.Mobile.Workspace;
using Octopus.Terminal.AwAUI;
using MobileButton = AwA.Arc.Mobile.Button;
using MobileButtonVariant = AwA.Arc.Mobile.ButtonVariant;

namespace Octopus.Mobile.Terminals;

/// <summary>
/// Mobile remote terminal page hosting <see cref="TerminalControl"/> (from <c>Octopus.Terminal.AwAUI</c>),
/// Fit-to-Phone size claim toggle, sticky CTRL/ALT virtual accessory toolbar (ESC/TAB/CTRL/ALT/Enter/Arrows/
/// Ctrl+C/Ctrl+D/Paste/A−/A+), disconnect/reconnect banner, and touch line composer.
/// </summary>
public sealed class TerminalPage : AwAUI.UI.Component, IClosablePage
{
    private readonly TerminalControl _terminal = new();
    private bool _started;
    private bool _fitted;
    private bool _ctrlSticky;
    private bool _altSticky;
    private bool _composerMode = true;
    private string _composeLine = string.Empty;
    private bool _disconnected;
    private bool _reconnecting;
    private string? _disconnectReason;

    public required RemoteSession Session { get; set; }
    public IRemoteWorkspace? Workspace { get; set; }
    public INavigator? Navigator { get; set; }
    public MobileSafeAreaState? SafeArea { get; set; }

    public TerminalControl Terminal => _terminal;

    public bool IsFitted => _fitted;

    public bool IsCtrlSticky => _ctrlSticky;

    public bool IsAltSticky => _altSticky;

    public bool IsDisconnected => _disconnected || !Session.Project.Host.IsOnline;

    public float FontSize => _terminal.FontSize;

    protected override void OnMount()
    {
        _terminal.FontSize = (float)MobilePreferences.Current.TerminalFontSize;
        _terminal.Exited += OnTerminalExited;
        _terminal.StartFailed += OnTerminalStartFailed;
        Session.Project.Host.PropertyChanged += OnHostPropertyChanged;

        if (!_started)
        {
            _started = true;
            var workspace = Workspace ?? MobileHost.Workspace;
            var factory = workspace.OpenTerminal(Session);
            var spec = new LaunchSpec("zsh", [], Session.Project.Path, new Dictionary<string, string>());
            _terminal.Start(spec, factory);
        }

        SafeArea?.SafeAreaChanged += OnSafeAreaChanged;
    }

    protected override void OnUnmount()
    {
        _terminal.Exited -= OnTerminalExited;
        _terminal.StartFailed -= OnTerminalStartFailed;
        Session.Project.Host.PropertyChanged -= OnHostPropertyChanged;
        SafeArea?.SafeAreaChanged -= OnSafeAreaChanged;
    }

    public void OnClosed()
    {
        var workspace = Workspace ?? MobileHost.Workspace;
        workspace.CloseTerminal(Session);
    }

    private void OnSafeAreaChanged(AwAUI.Platform.Thickness _) { if (IsMounted) Invalidate(); }

    private void OnTerminalExited(object? sender, int? exitCode)
    {
        MobileUiDispatcher.Post(() =>
        {
            _disconnected = true;
            _disconnectReason = exitCode is { } code
                ? MobileLangResources.Format(MobileLangResourceKind.ConversationExitCode, code)
                : MobileLangResources.Get(MobileLangResourceKind.LinkOffline);
            if (IsMounted) Invalidate();
        });
    }

    private void OnTerminalStartFailed(object? sender, Exception ex)
    {
        MobileUiDispatcher.Post(() =>
        {
            _disconnected = true;
            _disconnectReason = ex.Message;
            if (IsMounted) Invalidate();
        });
    }

    private void OnHostPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(RemoteHost.Link) or nameof(RemoteHost.IsOnline))
        {
            MobileUiDispatcher.Post(() =>
            {
                if (!Session.Project.Host.IsOnline)
                {
                    _disconnected = true;
                    _disconnectReason ??= MobileLangResources.Get(MobileLangResourceKind.LinkOffline);
                }
                if (IsMounted) Invalidate();
            });
        }
    }

    /// <summary>
    /// Translates a printable character with active sticky Ctrl and/or Alt modifiers into the VT byte sequence:
    /// Ctrl+A..Z maps to 0x01..0x1A, Ctrl+[ to 0x1B, Ctrl+\ to 0x1C, Ctrl+] to 0x1D, Ctrl+^ to 0x1E,
    /// Ctrl+_ to 0x1F, Ctrl+@/Space to 0x00, Ctrl+? to 0x7F; Alt prepends ESC (0x1B).
    /// </summary>
    public static bool TryTranslateStickyChar(char ch, bool ctrl, bool alt, out string sequence)
    {
        if (!ctrl && !alt)
        {
            sequence = ch.ToString();
            return false;
        }

        var result = ch;
        if (ctrl)
        {
            var upper = char.ToUpperInvariant(ch);
            if (upper is >= 'A' and <= 'Z')
            {
                result = (char)(upper - 'A' + 1);
            }
            else
            {
                result = ch switch
                {
                    '@' or ' ' => '\x00',
                    '[' => '\x1B',
                    '\\' => '\x1C',
                    ']' => '\x1D',
                    '^' => '\x1E',
                    '_' => '\x1F',
                    '?' => '\x7F',
                    _ => ch,
                };
            }
        }

        sequence = alt ? "\x1B" + result : result.ToString();
        return true;
    }

    /// <summary>
    /// Sends typed character input to the terminal, applying and clearing active sticky Ctrl/Alt modifiers
    /// on the first character so sticky <c>CTRL*</c> / <c>ALT*</c> always emits real control sequences.
    /// </summary>
    public void SendCharacterInput(string text)
    {
        if (string.IsNullOrEmpty(text)) return;

        if ((_ctrlSticky || _altSticky) && TryTranslateStickyChar(text[0], _ctrlSticky, _altSticky, out var sequence))
        {
            _ctrlSticky = false;
            _altSticky = false;
            _terminal.SendText(sequence);
            if (text.Length > 1)
            {
                _terminal.SendText(text[1..]);
            }
            if (IsMounted) Invalidate();
            return;
        }

        _terminal.SendText(text);
    }

    public void SendShortcut(string keyLabel)
    {
        var activeMods = (_ctrlSticky ? KeyMods.Ctrl : KeyMods.None) | (_altSticky ? KeyMods.Alt : KeyMods.None);
        switch (keyLabel)
        {
            case "ESC":
                _terminal.SendKey(TerminalKey.Escape, activeMods);
                ClearStickyMods();
                break;
            case "TAB":
                _terminal.SendKey(TerminalKey.Tab, activeMods);
                ClearStickyMods();
                break;
            case "ENTER":
                _terminal.SendKey(TerminalKey.Enter, activeMods);
                ClearStickyMods();
                break;
            case "UP":
                _terminal.SendKey(TerminalKey.ArrowUp, activeMods);
                ClearStickyMods();
                break;
            case "DOWN":
                _terminal.SendKey(TerminalKey.ArrowDown, activeMods);
                ClearStickyMods();
                break;
            case "LEFT":
                _terminal.SendKey(TerminalKey.ArrowLeft, activeMods);
                ClearStickyMods();
                break;
            case "RIGHT":
                _terminal.SendKey(TerminalKey.ArrowRight, activeMods);
                ClearStickyMods();
                break;
            case "CTRL+C":
                _terminal.SendKey(TerminalKey.C, KeyMods.Ctrl);
                ClearStickyMods();
                break;
            case "CTRL+D":
                _terminal.SendKey(TerminalKey.D, KeyMods.Ctrl);
                ClearStickyMods();
                break;
            case "CTRL":
                _ctrlSticky = !_ctrlSticky;
                break;
            case "ALT":
                _altSticky = !_altSticky;
                break;
            case "PASTE":
                _ = PasteFromClipboardAsync();
                break;
            case "FONT-":
                AdjustFontSize(-1);
                break;
            case "FONT+":
                AdjustFontSize(1);
                break;
            default:
                if (keyLabel.Length == 1 && (_ctrlSticky || _altSticky))
                {
                    SendCharacterInput(keyLabel);
                    return;
                }
                break;
        }
        if (IsMounted) Invalidate();
    }

    public void SendComposeLine()
    {
        if (string.IsNullOrEmpty(_composeLine)) return;
        if (_ctrlSticky || _altSticky)
        {
            SendCharacterInput(_composeLine);
            _composeLine = string.Empty;
            if (IsMounted) Invalidate();
            return;
        }

        _terminal.SendText(_composeLine + "\r");
        _composeLine = string.Empty;
        if (IsMounted) Invalidate();
    }

    private void ClearStickyMods()
    {
        _ctrlSticky = false;
        _altSticky = false;
    }

    private void AdjustFontSize(double delta)
    {
        MobilePreferences.Current.TerminalFontSize += delta;
        _terminal.FontSize = (float)MobilePreferences.Current.TerminalFontSize;
    }

    private async Task PasteFromClipboardAsync()
    {
        try
        {
            if (Root?.Input.Clipboard is not { } clipboard) return;
            var text = await clipboard.GetTextAsync().ConfigureAwait(false);
            if (string.IsNullOrEmpty(text)) return;

            MobileUiDispatcher.Post(() =>
            {
                if (!IsMounted) return;
                _terminal.PasteText(text);
            });
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or NotSupportedException)
        {
        }
    }

    private async Task ReconnectAsync(IRemoteWorkspace workspace)
    {
        if (_reconnecting) return;
        _reconnecting = true;
        if (IsMounted) Invalidate();

        try
        {
            if (workspace is LiveRemoteWorkspace live && !Session.Project.Host.IsOnline)
            {
                await live.ReconnectHostAsync(Session.Project.Host.Id).ConfigureAwait(false);
            }

            MobileUiDispatcher.Post(() =>
            {
                if (!IsMounted) return;
                var factory = workspace.OpenTerminal(Session);
                var spec = new LaunchSpec("zsh", [], Session.Project.Path, new Dictionary<string, string>());
                _terminal.Start(spec, factory);
                _disconnected = false;
                _disconnectReason = null;
                _reconnecting = false;
                Invalidate();
            });
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or TimeoutException)
        {
            MobileUiDispatcher.Post(() =>
            {
                _reconnecting = false;
                _disconnected = true;
                _disconnectReason = ex.Message;
                if (IsMounted) Invalidate();
            });
        }
    }

    private void OnComposerValueChanged(string next)
    {
        if ((_ctrlSticky || _altSticky)
            && next.Length == _composeLine.Length + 1
            && next.StartsWith(_composeLine, StringComparison.Ordinal))
        {
            SendCharacterInput(next[^1].ToString());
            return;
        }

        _composeLine = next;
        if (IsMounted) Invalidate();
    }

    private void OnTerminalKeyDown(KeyEvent e)
    {
        if (!(_ctrlSticky || _altSticky)) return;
        if (e.Key is { Length: 1 } key)
        {
            SendCharacterInput(key);
            e.PreventDefault();
            e.StopPropagation();
        }
    }

    protected override Node Build()
    {
        var workspace = Workspace ?? MobileHost.Workspace;
        var shortcutBar = new Div
        {
            Class = "mob-shortcut-bar",
            Children =
            [
                BuildShortcutChip("ESC", "ESC"),
                BuildShortcutChip("TAB", "TAB"),
                BuildShortcutChip("CTRL", _ctrlSticky ? "CTRL*" : "CTRL", active: _ctrlSticky),
                BuildShortcutChip("ALT", _altSticky ? "ALT*" : "ALT", active: _altSticky),
                BuildShortcutChip("ENTER", "↵"),
                BuildShortcutChip("UP", "↑"),
                BuildShortcutChip("DOWN", "↓"),
                BuildShortcutChip("LEFT", "←"),
                BuildShortcutChip("RIGHT", "→"),
                BuildShortcutChip("CTRL+C", "^C"),
                BuildShortcutChip("CTRL+D", "^D"),
                BuildShortcutChip("PASTE", "Paste"),
                BuildShortcutChip("FONT-", "A−"),
                BuildShortcutChip("FONT+", "A+"),
            ],
        };
        shortcutBar.Attributes["data-testid"] = "terminal-shortcut-bar";

        var footerChildren = new List<Node> { shortcutBar };
        if (_composerMode)
        {
            footerChildren.Add(new Div
            {
                Class = "mob-composer",
                Children =
                [
                    new Div
                    {
                        Class = "mob-composer-row",
                        Children =
                        [
                            new IconButton
                            {
                                Icon = ArcIcons.Keyboard,
                                Variant = IconButtonVariant.Plain,
                                AriaLabel = MobileLangResources.Get(MobileLangResourceKind.UseKeyboard),
                                OnClick = ev =>
                                {
                                    _composerMode = false;
                                    if (IsMounted) Invalidate();
                                },
                            },
                            new Div
                            {
                                Class = "mob-col",
                                Children =
                                [
                                    new TextField
                                    {
                                        Placeholder = MobileLangResources.Get(MobileLangResourceKind.ReplyPlaceholder),
                                        Value = _composeLine,
                                        ValueChanged = OnComposerValueChanged,
                                        OnSubmit = _ => SendComposeLine(),
                                    },
                                ],
                            },
                            new IconButton
                            {
                                Icon = ArcIcons.ArrowUp,
                                Variant = IconButtonVariant.Filled,
                                AriaLabel = MobileLangResources.Get(MobileLangResourceKind.Send),
                                OnClick = _ => SendComposeLine(),
                            },
                        ],
                    },
                ],
            });
        }
        else
        {
            footerChildren.Add(new Div
            {
                Class = "mob-composer",
                Children =
                [
                    new MobileButton
                    {
                        Label = MobileLangResources.Get(MobileLangResourceKind.UseComposer),
                        Variant = MobileButtonVariant.Tinted,
                        FullWidth = true,
                        Class = "mob-btn-stretch",
                        OnClick = ev =>
                        {
                            _composerMode = true;
                            if (IsMounted) Invalidate();
                        },
                    },
                ],
            });
        }

        var termHost = new Div
        {
            Class = "mob-term-host",
            OnKeyDown = OnTerminalKeyDown,
            Children = [_terminal],
        };
        termHost.Attributes["data-testid"] = "mobile-terminal-host";

        var pageChildren = new List<Node>();
        if (IsDisconnected)
        {
            var banner = new Div
            {
                Class = "mob-banner-warn",
                Children =
                [
                    new Text(_disconnectReason ?? MobileLangResources.Get(MobileLangResourceKind.LinkOffline)) { Class = "mob-col mob-card-muted" },
                    new MobileButton
                    {
                        Label = MobileLangResources.Get(MobileLangResourceKind.ConversationReconnect),
                        Icon = ArcIcons.RefreshCw,
                        Variant = MobileButtonVariant.Filled,
                        Disabled = _reconnecting,
                        IsLoading = _reconnecting,
                        Class = "mob-chip",
                        OnClick = ev => _ = ReconnectAsync(workspace),
                    },
                ],
            };
            banner.Attributes["data-testid"] = "terminal-reconnect-banner";
            pageChildren.Add(banner);
        }

        pageChildren.Add(termHost);

        return new Page
        {
            Title = Session.Title,
            SafeAreaTop = SafeArea?.Top ?? 0,
            SafeAreaBottom = SafeArea?.Bottom ?? 0,
            KeyboardSource = SafeArea?.KeyboardSource,
            Scrollable = false,
            Header = new Navbar
            {
                Title = Session.Title,
                Subtitle = $"{Session.Project.Host.Name} · {Session.Project.Name}",
                ShowBackButton = true,
                BackLabel = MobileLangResources.Get(MobileLangResourceKind.Back),
                OnBack = () => Navigator?.Back(),
                Trailing = new MobileButton
                {
                    Label = _fitted
                        ? MobileLangResources.Get(MobileLangResourceKind.ReturnSize)
                        : MobileLangResources.Get(MobileLangResourceKind.FitToPhone),
                    Variant = MobileButtonVariant.Tinted,
                    OnClick = ev =>
                    {
                        _fitted = !_fitted;
                        if (_fitted)
                        {
                            var cols = _terminal.ViewGridSize?.Columns ?? 60;
                            var rows = _terminal.ViewGridSize?.Rows ?? 24;
                            _ = workspace.ClaimSizeAsync(Session, cols, rows);
                        }
                        else
                        {
                            _ = workspace.ReleaseSizeAsync(Session);
                        }
                        if (IsMounted) Invalidate();
                    },
                },
            },
            Footer = new Div { Children = [.. footerChildren] },
            Children = [.. pageChildren],
        };
    }

    private Node BuildShortcutChip(string code, string label, bool active = false) =>
        new MobileButton
        {
            Label = label,
            Variant = active ? MobileButtonVariant.Filled : MobileButtonVariant.Tinted,
            Class = "mob-chip",
            OnClick = _ => SendShortcut(code),
        };
}
