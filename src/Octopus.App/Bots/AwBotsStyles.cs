using AwAUI.UI;
using Octopus.Localization;

namespace Octopus.App.Bots;

/// <summary>
/// Registers Arc-aligned static CSS for the Octopus Bots ecosystem matching the frozen Avalonia reference 1:1:
/// BotPanelView sidebar, high-contrast + New Bot CTA, starter template cards, 22x22 rounded-6px avatars with
/// 8px status dot, 2x2 group avatar clusters, BotRightPanelView with ExplorerTabGroup icon/label pills,
/// 44x44 rounded-12px identity avatar, Automations grouped card, GroupRoomView, and Calendar.
/// </summary>
[StylesheetAsset("AwBotsStyles.css")]
public static partial class AwBotsStyles
{
    public const string SourceName = "octopus:bots/styles.css";

    private static int s_registered;

    public static void EnsureRegistered()
    {
        if (Interlocked.Exchange(ref s_registered, 1) == 0)
        {
            AppStyleSheets.RegisterOrUpdate(Css, SourceName);
        }
    }
}

/// <summary>Lightweight stage wrapper binding a <see cref="Ref{Element}"/> for horizontal tab-switch entrance motion.</summary>
internal sealed class AwBotStageMotionHost : Component
{
    public Ref<Element>? MotionRef { get; set; }

    public string? Class { get; set; }

    public string? DataSlot { get; set; }

    public NodeList? Children { get; set; }

    protected override Node Build()
    {
        var div = new Div
        {
            Key = "bot-stage-motion",
            Ref = MotionRef,
            Class = Class,
            Children = Children ?? [],
        };

        if (!string.IsNullOrEmpty(DataSlot))
        {
            div.Attributes["data-slot"] = DataSlot;
        }

        return div;
    }

    protected override bool PropsEqual(Component other) => false;

    protected override void AdoptProps(Component other)
    {
        var o = (AwBotStageMotionHost)other;
        MotionRef = o.MotionRef;
        Class = o.Class;
        DataSlot = o.DataSlot;
        Children = o.Children;
    }
}
