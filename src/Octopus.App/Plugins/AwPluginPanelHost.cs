using System.Text.Json.Nodes;
using AwA.Arc;
using AwAUI.UI;
using ArcButton = AwA.Arc.Button;
using Component = AwAUI.UI.Component;

namespace Octopus.App.Plugins;

/// <summary>
/// Hosts a plugin-contributed declarative UI panel inside the Explorer or workspace using
/// <see cref="AwPluginUiRenderer"/> (zero reflection).
/// </summary>
public sealed class AwPluginPanelHost : Component
{
    public string PanelId { get; set; } = string.Empty;

    public string Title { get; set; } = string.Empty;

    public JsonNode? Tree { get; set; }

    public IAwPluginUiEventSink? EventSink { get; set; }

    public bool IsLoading { get; set; }

    public string? ErrorMessage { get; set; }

    public Action? OnRefresh { get; set; }

    protected override Node Build()
    {
        Node body;
        if (!string.IsNullOrWhiteSpace(ErrorMessage))
        {
            body = new Alert
            {
                Tone = AlertTone.Danger,
                Title = "Plugin panel error",
                Description = ErrorMessage,
            };
        }
        else if (IsLoading)
        {
            body = new Div
            {
                Style = "display: flex; align-items: center; justify-content: center; padding: 24px;",
                Children = { new ProgressRing { Indeterminate = true, Size = 24f } },
            };
        }
        else if (EventSink is not null && Tree is not null)
        {
            var renderer = new AwPluginUiRenderer(EventSink);
            body = renderer.Render(Tree);
        }
        else
        {
            body = new EmptyState
            {
                Icon = ArcIcons.Package,
                Title = Title,
                Description = "Waiting for plugin view output.",
            };
        }

        var root = new Div
        {
            Attributes =
            {
                ["data-slot"] = "plugin-panel-host",
                ["data-panel-id"] = PanelId,
            },
            Style = "display: flex; flex-direction: column; width: 100%; height: 100%; padding: 8px; gap: 8px;",
        };

        if (!string.IsNullOrWhiteSpace(Title) || OnRefresh is not null)
        {
            var header = new Div
            {
                Style = "display: flex; flex-direction: row; align-items: center; justify-content: space-between; gap: 6px;",
                Children =
                {
                    new Span
                    {
                        Style = "font-size: var(--arc-type-sm); font-weight: 600;",
                        Children = { new Text(Title) },
                    },
                },
            };

            if (OnRefresh is not null)
            {
                header.Children.Add(new ArcButton
                {
                    Variant = ButtonVariant.Ghost,
                    Size = ControlSize.Small,
                    OnClick = _ => OnRefresh?.Invoke(),
                    Children = new NodeList { new Icon { Document = ArcIcons.RefreshCw, Size = "12px" } },
                });
            }

            root.Children.Add(header);
        }

        root.Children.Add(new ScrollArea
        {
            Orientation = ScrollOrientation.Vertical,
            ShowFadeMask = false,
            Class = "flex-1",
            Children = new NodeList { body },
        });

        return root;
    }

    protected override bool PropsEqual(Component other) => false;

    protected override void AdoptProps(Component other)
    {
        var o = (AwPluginPanelHost)other;
        PanelId = o.PanelId;
        Title = o.Title;
        Tree = o.Tree;
        EventSink = o.EventSink;
        IsLoading = o.IsLoading;
        ErrorMessage = o.ErrorMessage;
        OnRefresh = o.OnRefresh;
    }
}
