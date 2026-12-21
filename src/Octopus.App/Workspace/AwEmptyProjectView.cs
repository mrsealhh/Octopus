using AwA.Arc;
using AwAUI.Svg;
using AwAUI.UI;
using Octopus.App.Shell;
using Octopus.App.Localization;
using ArcButton = AwA.Arc.Button;

namespace Octopus.App.Workspace;

/// <summary>
/// Empty project landing view shown inside <see cref="AwWorkspaceView"/> when the active project has no open tabs.
/// 1:1 AwAUI counterpart of <c>EmptyProjectView</c>.
/// </summary>
public sealed class AwEmptyProjectView : Component
{
    public Action? OnNewTerminal { get; set; }

    public Action? OnNewAgent { get; set; }

    public Action? OnOpenFile { get; set; }

    protected override Node Build()
    {
        var tiles = new NodeList
        {
            BuildTile(ArcIcons.Terminal, AppLangResources.Get(AppLangResourceKind.NewTerminal), OnNewTerminal, "empty-new-terminal"),
            BuildTile(ArcIcons.Sparkles, AppLangResources.Get(AppLangResourceKind.NewAgent), OnNewAgent, "empty-new-agent"),
            BuildTile(ArcIcons.FileText, AppLangResources.Get(AppLangResourceKind.OpenFile), OnOpenFile, "empty-open-file"),
        };

        var root = new Div
        {
            Style = "display:flex;flex-direction:column;align-items:center;justify-content:center;width:100%;height:100%;padding:24px;gap:12px;",
            Children =
            [
                new AwBrandLogoIcon { Alt = "Octopus", Size = 56 },
                new Text(AppLangResources.Get(AppLangResourceKind.EmptyProjectTitle))
                {
                    Style = "font-size:var(--arc-type-lg);font-weight:600;color:var(--arc-foreground);",
                },
                new Text(AppLangResources.Get(AppLangResourceKind.EmptyProjectBody))
                {
                    Style = "font-size:var(--arc-type-sm);color:var(--arc-text-secondary);max-width:380px;",
                },
                new Div
                {
                    Style = "display:flex;flex-direction:row;gap:10px;margin-top:8px;",
                    Children = tiles,
                },
            ],
        };
        root.Attributes["data-slot"] = "empty-project-view";
        return root;
    }

    private static ArcButton BuildTile(SvgDocument icon, string label, Action? onClick, string slot) =>
        new()
        {
            Variant = ButtonVariant.Secondary,
            Size = ControlSize.Large,
            OnClick = _ => onClick?.Invoke(),
            Rest = new AttributeDictionary { ["data-action"] = slot },
            Children =
            [
                new Div
                {
                    Style = "display:flex;flex-direction:column;align-items:center;justify-content:center;gap:6px;width:96px;padding:8px 4px;",
                    Children =
                    [
                        new Svg(icon) { Style = "width:20px;height:20px;" },
                        new Text(label) { Style = "font-size:12px;" },
                    ],
                },
            ],
        };

    protected override bool PropsEqual(Component other) =>
        other is AwEmptyProjectView;

    protected override void AdoptProps(Component other)
    {
        var o = (AwEmptyProjectView)other;
        OnNewTerminal = o.OnNewTerminal;
        OnNewAgent = o.OnNewAgent;
        OnOpenFile = o.OnOpenFile;
    }
}
