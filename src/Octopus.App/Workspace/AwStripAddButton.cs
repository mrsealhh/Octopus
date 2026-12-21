using AwA.Arc;
using AwAUI.UI;
using Octopus.App.Localization;
using ArcButton = AwA.Arc.Button;

namespace Octopus.App.Workspace;

/// <summary>
/// Compact <c>+</c> tab-strip button for opening a new terminal or agent tab inside a dock group.
/// 1:1 AwAUI counterpart of <c>StripAddButton</c>.
/// </summary>
public sealed class AwStripAddButton : Component
{
    public Action? OnAddTab { get; set; }

    protected override Node Build()
    {
        var host = new Div
        {
            Class = "octopus-icon-inline",
            Children =
            [
                new ArcButton
                {
                    Variant = ButtonVariant.Ghost,
                    Size = ControlSize.Small,
                    OnClick = _ => OnAddTab?.Invoke(),
                    Rest = new AttributeDictionary
                    {
                        ["data-action"] = "strip-add-tab",
                        ["aria-label"] = AppLangResources.Get(AppLangResourceKind.NewTab),
                    },
                    Children = [new Svg(ArcIcons.Plus) { Style = "width:14px;height:14px;" }],
                },
            ],
        };
        host.Attributes["data-slot"] = "strip-add-button";
        return host;
    }

    protected override bool PropsEqual(Component other) => other is AwStripAddButton;

    protected override void AdoptProps(Component other)
    {
        OnAddTab = ((AwStripAddButton)other).OnAddTab;
    }
}
