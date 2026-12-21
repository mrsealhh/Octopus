using AwA.Arc;
using AwAUI.UI;
using Octopus.App.Shell;
using Octopus.App.Localization;
using ArcButton = AwA.Arc.Button;

namespace Octopus.App.Workspace;

/// <summary>
/// Welcome landing view shown inside <see cref="AwWorkspaceView"/> when no project exists on the current device.
/// 1:1 AwAUI counterpart of <c>NoProjectView</c>.
/// </summary>
public sealed class AwNoProjectView : Component
{
    public Action? OnNewProject { get; set; }

    protected override Node Build()
    {
        var root = new Div
        {
            Style = "display:flex;flex-direction:column;align-items:center;justify-content:center;width:100%;height:100%;padding:24px;gap:12px;",
            Children =
            [
                new AwBrandLogoIcon { Alt = "Octopus", Size = 56 },
                new Text(AppLangResources.Get(AppLangResourceKind.WelcomeTitle))
                {
                    Style = "font-size:var(--arc-type-lg);font-weight:600;color:var(--arc-foreground);",
                },
                new Text(AppLangResources.Get(AppLangResourceKind.WelcomeBody))
                {
                    Style = "font-size:var(--arc-type-sm);color:var(--arc-text-secondary);max-width:380px;",
                },
                new ArcButton
                {
                    Variant = ButtonVariant.Primary,
                    Size = ControlSize.Medium,
                    OnClick = _ => OnNewProject?.Invoke(),
                    Rest = new AttributeDictionary { ["data-action"] = "welcome-new-project" },
                    Children = [new Text(AppLangResources.Get(AppLangResourceKind.NewProject))],
                },
            ],
        };
        root.Attributes["data-slot"] = "no-project-view";
        return root;
    }

    protected override bool PropsEqual(Component other) =>
        other is AwNoProjectView;

    protected override void AdoptProps(Component other)
    {
        var o = (AwNoProjectView)other;
        OnNewProject = o.OnNewProject;
    }
}
