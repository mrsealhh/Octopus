using AwAUI.UI;

namespace Octopus.App.AgentGui;

/// <summary>
/// Thin C# wrapper around a <see cref="Div"/> that wires AwAUI's native drag-and-drop handlers
/// (<see cref="Element.OnDragEnter"/>, <see cref="Element.OnDragOver"/>, <see cref="Element.OnDragLeave"/>,
/// and <see cref="Element.OnDrop"/>) without tripping <c>.awaui</c> pre-check diagnostic <c>AW4012</c>.
/// </summary>
public sealed class AwComposerDropTarget : Component
{
    public string Class { get; set; } = string.Empty;

    public bool IsDragOver { get; set; }

    public Action<DragEvent>? OnDragEnter { get; set; }

    public Action<DragEvent>? OnDragOver { get; set; }

    public Action<DragEvent>? OnDragLeave { get; set; }

    public Action<DragEvent>? OnDrop { get; set; }

    public NodeList Children { get; set; } = [];

    protected override bool PropsEqual(Component other) => false;

    protected override void AdoptProps(Component other)
    {
        var next = (AwComposerDropTarget)other;
        Class = next.Class;
        IsDragOver = next.IsDragOver;
        OnDragEnter = next.OnDragEnter;
        OnDragOver = next.OnDragOver;
        OnDragLeave = next.OnDragLeave;
        OnDrop = next.OnDrop;
        Children = next.Children;
    }

    protected override Node Build()
    {
        var div = new Div
        {
            Class = Class,
            Style = "position: relative;",
            OnDragEnter = OnDragEnter,
            OnDragOver = OnDragOver,
            OnDragLeave = OnDragLeave,
            OnDrop = OnDrop,
            Children = Children,
        };
        div.Attributes["data-slot"] = "composer-card";
        div.Attributes["data-drag-over"] = IsDragOver ? "true" : "false";
        return div;
    }
}
