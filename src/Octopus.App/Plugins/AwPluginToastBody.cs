using System.Text.Json.Nodes;
using AwA.Arc;
using AwAUI.UI;
using Component = AwAUI.UI.Component;

namespace Octopus.App.Plugins;

/// <summary>
/// Renders plugin-contributed toast notifications using <see cref="Toast"/> with optional declarative
/// <see cref="AwPluginUiRenderer"/> body content.
/// </summary>
public sealed class AwPluginToastBody : Component
{
    public string PluginId { get; set; } = string.Empty;

    public string Title { get; set; } = string.Empty;

    public string? Description { get; set; }

    public ToastTone Tone { get; set; } = ToastTone.Info;

    public string? ActionLabel { get; set; }

    public Action? OnAction { get; set; }

    public Action? OnDismiss { get; set; }

    public JsonNode? CustomBodyTree { get; set; }

    public IAwPluginUiEventSink? EventSink { get; set; }

    protected override Node Build()
    {
        var toast = new Toast
        {
            Title = Title,
            Description = Description,
            Tone = Tone,
            ActionLabel = ActionLabel,
            OnAction = OnAction,
            Dismissible = OnDismiss is not null,
            OnDismiss = OnDismiss,
            Open = true,
            Rest = new AttributeDictionary
            {
                ["data-slot"] = "plugin-toast-card",
                ["data-plugin-id"] = PluginId,
            },
        };

        var root = new Div
        {
            Attributes =
            {
                ["data-slot"] = "plugin-toast-body",
                ["data-plugin-id"] = PluginId,
            },
            Style = "display: flex; flex-direction: column; gap: 6px;",
            Children = { toast },
        };

        if (CustomBodyTree is not null && EventSink is not null)
        {
            root.Children.Add(new Div
            {
                Attributes = { ["data-slot"] = "plugin-toast-custom-content" },
                Style = "padding: 4px 8px;",
                Children = { new AwPluginUiRenderer(EventSink).Render(CustomBodyTree) },
            });
        }

        return root;
    }

    protected override bool PropsEqual(Component other) => false;

    protected override void AdoptProps(Component other)
    {
        var o = (AwPluginToastBody)other;
        PluginId = o.PluginId;
        Title = o.Title;
        Description = o.Description;
        Tone = o.Tone;
        ActionLabel = o.ActionLabel;
        OnAction = o.OnAction;
        OnDismiss = o.OnDismiss;
        CustomBodyTree = o.CustomBodyTree;
        EventSink = o.EventSink;
    }
}
