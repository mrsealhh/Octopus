using AwA.Arc;
using AwAUI.Platform;
using AwAUI.UI;

namespace Octopus.App.Shell;

/// <summary>
/// Draggable top-row strip for frameless / extended-client-area windows.
/// Sets <c>data-window-region="caption"</c> for native OS non-client hit testing and handles left-button drag-move
/// plus double-tap maximize/restore as a fallback.
/// </summary>
public sealed class AwWindowDragStrip : Component
{
    public AwWindowChromeController? Chrome { get; set; }

    public string? Class { get; set; }

    public string? Style { get; set; }

    public string? DataSlot { get; set; }

    public NodeList? Children { get; set; }

    protected override Node Build()
    {
        var chrome = Chrome;
        var window = chrome?.Window ?? HostWindow;
        var div = new Div
        {
            Class = Class,
            Style = Style,
            OnPointerDown = e =>
            {
                if (e.Button == PointerButtons.Left)
                {
                    if (chrome is not null)
                    {
                        chrome.BeginDragMove();
                    }
                    else
                    {
                        window?.BeginDragMove();
                    }
                }
            },
            OnDoubleTap = _ =>
            {
                if (chrome is not null)
                {
                    chrome.ToggleMaximize();
                }
                else
                {
                    window?.ToggleMaximize();
                }
            },
            Children = Children ?? [],
        };

        div.Attributes["data-window-region"] = "caption";
        if (!string.IsNullOrEmpty(DataSlot))
        {
            div.Attributes["data-slot"] = DataSlot;
        }

        return div;
    }

    protected override bool PropsEqual(Component other) => false;

    protected override void AdoptProps(Component other)
    {
        var o = (AwWindowDragStrip)other;
        Chrome = o.Chrome;
        Class = o.Class;
        Style = o.Style;
        DataSlot = o.DataSlot;
        Children = o.Children;
    }
}

/// <summary>
/// Renders the embedded Octopus brand logo (<c>logo.png</c> with vector fallback) for shell chrome capsules.
/// </summary>
public sealed class AwBrandLogoIcon : Component
{
    public string Alt { get; set; } = "Octopus";

    public float Size { get; set; } = 18f;

    protected override Node Build() => AwCustomTitleBar.BuildAppLogoNode(Alt, Size);

    protected override bool PropsEqual(Component other) =>
        other is AwBrandLogoIcon o
        && string.Equals(o.Alt, Alt, StringComparison.Ordinal)
        && Math.Abs(o.Size - Size) < 0.01f;

    protected override void AdoptProps(Component other)
    {
        var o = (AwBrandLogoIcon)other;
        Alt = o.Alt;
        Size = o.Size;
    }
}

/// <summary>
/// Renders platform-appropriate custom window caption buttons (Min/Max/Close) when required by
/// <see cref="AwWindowChromeController.ShowCustomCaptionButtons"/>. Hidden on macOS when
/// <see cref="WindowDecorations.ExtendClientArea"/> already renders native traffic lights.
/// </summary>
public sealed class AwWindowCaptionHost : Component
{
    public AwWindowChromeController? Chrome { get; set; }

    public string? Class { get; set; }

    public string? DataSlot { get; set; }

    protected override Node Build()
    {
        var chrome = Chrome;
        if (chrome is null || !chrome.ShowCustomCaptionButtons)
        {
            return new Fragment([]);
        }

        var window = chrome.Window ?? HostWindow;
        var buttons = new WindowCaptionButtons
        {
            StyleMode = chrome.CaptionStyle,
            IsMaximized = chrome.IsMaximized,
            CanMinimize = true,
            CanMaximize = window?.Resizable ?? true,
            CanClose = true,
            OnMinimize = () => chrome.Minimize(),
            OnMaximizeRestore = () => chrome.ToggleMaximize(),
            OnClose = () => chrome.Close(),
        };

        var host = new Div
        {
            Class = string.IsNullOrEmpty(Class)
                ? (chrome.CaptionStyle == WindowCaptionStyle.MacOS ? "octopus-traffic-lights" : "octopus-win-captions")
                : Class,
            OnPointerDown = static e => e.StopPropagation(),
            Children = [buttons],
        };
        host.Attributes["data-slot"] = string.IsNullOrEmpty(DataSlot)
            ? (chrome.CaptionStyle == WindowCaptionStyle.MacOS ? "octopus-traffic-lights" : "octopus-win-captions")
            : DataSlot;
        host.Attributes["data-window-region"] = "client";
        return host;
    }

    protected override bool PropsEqual(Component other) => false;

    protected override void AdoptProps(Component other)
    {
        var o = (AwWindowCaptionHost)other;
        Chrome = o.Chrome;
        Class = o.Class;
        DataSlot = o.DataSlot;
    }
}

/// <summary>
/// Mounts the 8 invisible perimeter resize grips around the window root when running in borderless
/// <see cref="WindowDecorations.None"/> mode and not maximized/fullscreen.
/// </summary>
public sealed class AwFramelessResizeGrips : Component
{
    public AwWindowChromeController? Chrome { get; set; }

    protected override Node Build()
    {
        if (Chrome is not { ShowResizeGrips: true } chrome)
        {
            return new Fragment([]);
        }

        return AwCustomTitleBar.BuildFramelessResizeGrips(chrome);
    }

    protected override bool PropsEqual(Component other) =>
        other is AwFramelessResizeGrips o
        && ReferenceEquals(o.Chrome, Chrome)
        && o.Chrome?.ShowResizeGrips == Chrome?.ShowResizeGrips;

    protected override void AdoptProps(Component other)
    {
        Chrome = ((AwFramelessResizeGrips)other).Chrome;
    }
}
