using AwAUI.UI;
using AwAUI.WebView;
using Component = AwAUI.UI.Component;

namespace Octopus.App.Plugins;

/// <summary>
/// Hosts a plugin-contributed webview built on <see cref="WebView"/> with
/// <c>AutoFreezeOnOverlay = true</c> unconditionally enabled and bidirectional <c>postMessage</c> bridging.
/// </summary>
public sealed class AwPluginWebviewHost : Component
{
    private WebView? _webView;

    public string PluginId { get; set; } = string.Empty;

    public string ViewId { get; set; } = string.Empty;

    public string? Html { get; set; }

    public Uri? HtmlBaseUri { get; set; }

    public Uri? Source { get; set; }

    public WebViewController Controller { get; set; } = new() { AutoFreezeOnOverlay = true };

    public WebViewBackend? Backend { get; set; }

    public Action<string>? OnMessageFromWebview { get; set; }

    public WebView? ActiveWebView => _webView;

    public bool IsAutoFreezeOnOverlayEnabled => _webView?.AutoFreezeOnOverlay ?? Controller.AutoFreezeOnOverlay;

    public void PostMessageToWebview(string jsonMessage)
    {
        ArgumentNullException.ThrowIfNull(jsonMessage);
        Controller.PostWebMessage(jsonMessage);
    }

    protected override Node Build()
    {
        Controller.AutoFreezeOnOverlay = true;

        var webView = new WebView
        {
            AutoFreezeOnOverlay = true,
            Controller = Controller,
            Backend = Backend,
            Html = Html,
            HtmlBaseUri = HtmlBaseUri,
            Source = Source,
            Style = "flex: 1; width: 100%; height: 100%;",
            AriaLabel = string.IsNullOrWhiteSpace(ViewId) ? PluginId : ViewId,
            OnWebMessageReceived = args => OnMessageFromWebview?.Invoke(args.Message),
        };
        _webView = webView;

        return new Div
        {
            Attributes =
            {
                ["data-slot"] = "plugin-webview-host",
                ["data-plugin-id"] = PluginId,
                ["data-autofreeze"] = "true",
            },
            Style = "display: flex; flex: 1; width: 100%; height: 100%; min-height: 0;",
            Children = { webView },
        };
    }

    protected override bool PropsEqual(Component other) => false;

    protected override void AdoptProps(Component other)
    {
        var o = (AwPluginWebviewHost)other;
        PluginId = o.PluginId;
        ViewId = o.ViewId;
        Html = o.Html;
        HtmlBaseUri = o.HtmlBaseUri;
        Source = o.Source;
        Controller = o.Controller;
        Controller.AutoFreezeOnOverlay = true;
        Backend = o.Backend;
        OnMessageFromWebview = o.OnMessageFromWebview;
    }
}
