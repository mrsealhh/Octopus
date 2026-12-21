using System.Text.Json.Nodes;
using AwA.Arc;
using AwAUI.UI;
using AwAUI.WebView;
using Octopus.App.Files;
using Component = AwAUI.UI.Component;

namespace Octopus.App.Plugins;

/// <summary>
/// Hosts a plugin-contributed custom file editor tab combining <see cref="AwFileHeaderBar"/> with either
/// a declarative <see cref="AwPluginUiRenderer"/> surface or an <see cref="AwPluginWebviewHost"/> surface.
/// </summary>
public sealed class AwPluginCustomEditorView : Component
{
    public string PluginId { get; set; } = string.Empty;

    public string EditorType { get; set; } = string.Empty;

    public AwFileLocation Location { get; set; } = AwFileLocation.Of("custom.file");

    public bool HasUnsavedChanges { get; set; }

    public bool IsReadOnly { get; set; }

    public JsonNode? DeclarativeTree { get; set; }

    public IAwPluginUiEventSink? EventSink { get; set; }

    public string? WebviewHtml { get; set; }

    public Uri? WebviewSource { get; set; }

    public WebViewController? WebviewController { get; set; }

    public WebViewBackend? WebviewBackend { get; set; }

    public Action<string>? OnWebviewMessage { get; set; }

    public Action? OnSave { get; set; }

    public Action? OnCopyPath { get; set; }

    public Action? OnReveal { get; set; }

    public void RefreshView()
    {
        if (IsMounted)
        {
            Invalidate();
        }
    }

    protected override Node Build()
    {
        var header = new AwFileHeaderBar
        {
            Folder = Location.Folder,
            FileName = Location.Label,
            FullPath = Location.DisplayPath,
            IsReadOnly = IsReadOnly,
            HasUnsavedChanges = HasUnsavedChanges,
            CanSave = HasUnsavedChanges && !IsReadOnly && OnSave is not null,
            MetaText = EditorType,
            OnSave = OnSave,
            OnCopyPath = OnCopyPath,
            OnReveal = OnReveal,
        };

        Node body;
        if (!string.IsNullOrWhiteSpace(WebviewHtml) || WebviewSource is not null)
        {
            body = new AwPluginWebviewHost
            {
                PluginId = PluginId,
                ViewId = EditorType,
                Html = WebviewHtml,
                Source = WebviewSource,
                Controller = WebviewController ?? new WebViewController { AutoFreezeOnOverlay = true },
                Backend = WebviewBackend,
                OnMessageFromWebview = OnWebviewMessage,
            };
        }
        else if (DeclarativeTree is not null && EventSink is not null)
        {
            body = new ScrollArea
            {
                Orientation = ScrollOrientation.Vertical,
                ShowFadeMask = false,
                Class = "flex-1 w-full",
                Children = new NodeList
                {
                    new Div
                    {
                        Style = "padding: 12px;",
                        Children = { new AwPluginUiRenderer(EventSink).Render(DeclarativeTree) },
                    },
                },
            };
        }
        else
        {
            body = new EmptyState
            {
                Icon = ArcIcons.FileCode,
                Title = Location.Label,
                Description = $"Custom editor \"{EditorType}\" has not rendered content yet.",
            };
        }

        return new Div
        {
            Attributes =
            {
                ["data-slot"] = "plugin-custom-editor",
                ["data-plugin-id"] = PluginId,
                ["data-editor-type"] = EditorType,
            },
            Style = "display: flex; flex-direction: column; width: 100%; height: 100%; min-height: 0; "
                + "background-color: var(--arc-background);",
            Children =
            {
                header,
                new Div
                {
                    Style = "display: flex; flex: 1; min-height: 0; width: 100%;",
                    Children = { body },
                },
            },
        };
    }

    protected override bool PropsEqual(Component other) => false;

    protected override void AdoptProps(Component other)
    {
        var o = (AwPluginCustomEditorView)other;
        PluginId = o.PluginId;
        EditorType = o.EditorType;
        Location = o.Location;
        HasUnsavedChanges = o.HasUnsavedChanges;
        IsReadOnly = o.IsReadOnly;
        DeclarativeTree = o.DeclarativeTree;
        EventSink = o.EventSink;
        WebviewHtml = o.WebviewHtml;
        WebviewSource = o.WebviewSource;
        WebviewController = o.WebviewController;
        WebviewBackend = o.WebviewBackend;
        OnWebviewMessage = o.OnWebviewMessage;
        OnSave = o.OnSave;
        OnCopyPath = o.OnCopyPath;
        OnReveal = o.OnReveal;
    }
}
