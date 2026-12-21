using AwA.Arc;
using AwA.Arc.Dock;
using AwA.Arc.Editor.Lsp;
using AwA.Arc.Terminal;
using AwA.Arc.Video;
using AwAUI.Media;
using AwAUI.UI;
using AwAUI.WebView;
using StreamMark.AwAUI;
using StreamMark.AwAUI.Extensions;
using StreamMark.AwAUI.Plugins;
using StreamMark.Mermaid;
using StreamMark.RaTeX;

namespace Octopus.Poc;

/// <summary>
/// Builds verified, compile-checked instances of the 6 core AwAUI / AwAUI.Arc subsystems for M0 probing.
/// </summary>
internal static class PocApiProbes
{
    public const string SampleMarkdown = """
        # Octopus AwAUI M0 StreamMark Probe

        Streaming Markdown with **Monarch syntax highlighting**, `Mermaid`, and `RaTeX`:

        ```csharp
        public static string Greet(string name) => $"Hello, {name}!";
        ```

        ```mermaid
        flowchart LR
            Core[Octopus.App.Core] --> AwAUI[Octopus.App]
            Core --> Mobile[Octopus.Mobile]
        ```

        Inline math $E = mc^2$ and display math:

        $$
        \int_{0}^{\infty} e^{-x^2}\,dx = \frac{\sqrt{\pi}}{2}
        $$
        """;

    public const string SampleOriginalCode = """
        namespace Octopus.Probe;

        public sealed class Greeting
        {
            public string Format(string name) => "Hello " + name;
        }
        """;

    public const string SampleModifiedCode = """
        namespace Octopus.Probe;

        public sealed class Greeting
        {
            public string Format(string name) => $"Hello, {name}!";
        }
        """;

    public const string SampleHtml = """
        <!doctype html>
        <html>
        <body style="font-family: -apple-system, sans-serif; padding: 16px; background: #14161a; color: #e5e7eb;">
          <h3>AwAUI.WebView AutoFreezeOnOverlay Probe</h3>
          <p>WebView overlays freeze automatically when menus or dialogs open.</p>
        </body>
        </html>
        """;

    public static MarkdownServices CreateMarkdownServices() => new()
    {
        Plugins = new IMarkdownPlugin[]
        {
            new MarkdownHighlightPlugin(),
            new MermaidPlugin(),
            new RaTeXPlugin(),
        },
        ContextMenu = true,
    };

    public static MarkdownStream CreateMarkdownStream(MarkdownServices services)
    {
        var stream = services.CreateStream(smooth: true);
        stream.Push(SampleMarkdown);
        stream.Complete();
        return stream;
    }

    public static ManagedVtBackend CreateTerminalBackend()
    {
        var backend = new ManagedVtBackend(columns: 100, rows: 28, maxScrollback: 2000)
        {
            Palette = TerminalPalette.DefaultDark,
        };
        backend.Feed("\u001b[1;36mOctopus AwAUI.Arc.Terminal Probe\u001b[0m\r\n");
        backend.Feed("\u001b[32m✓\u001b[0m ManagedVtBackend + ITerminalBackend ready\r\n");
        backend.Feed("user@octopus:~/code$ ");
        return backend;
    }

    public static DockWorkspace CreateDockWorkspace(MarkdownServices services, ManagedVtBackend terminalBackend)
    {
        var workspace = new DockWorkspace();

        var docPane = new DockPane("probe-markdown", "StreamMark", () => new Markdown
        {
            Text = SampleMarkdown,
            Services = services,
            Class = "p-4",
        });

        var editorPane = new DockPane("probe-editor", "CodeEditor", () => new CodeEditor
        {
            Text = SampleModifiedCode,
            LanguageId = "csharp",
            ShowMinimap = true,
            OnReady = ConfigureCodeEditorProbe,
        });

        var terminalPane = new DockPane("probe-terminal", "Terminal", () => new TerminalView
        {
            Backend = terminalBackend,
            FillContainer = true,
            ShowBorder = false,
        });

        var documentGroup = new DockGroup(DockGroupKind.Document, docPane, editorPane);
        var documentArea = new DockDocumentArea(documentGroup);
        var bottomGroup = new DockGroup(DockGroupKind.Tool, terminalPane);

        workspace.Root = new DockSplit(DockOrientation.Vertical, documentArea, bottomGroup);
        return workspace;
    }

    public static void ConfigureCodeEditorProbe(CodeEditor editor)
    {
        editor.SetGitLineChanges(
        [
            new CodeEditorGitLineChange(5, 5, CodeEditorGitChangeKind.Modified),
        ]);
    }

    /// <summary>
    /// Compile-time verification hook for LSP attachment extensions (not invoked without a live LSP server).
    /// </summary>
    public static IDisposable? VerifyLspExtensionSignatures(
        CodeEditor editor,
        LanguageClient? client,
        Uri documentUri)
    {
        if (client is null)
        {
            return null;
        }

        _ = editor.Document?.GetDiagnostics();
        return editor.AttachLanguageClient(client, documentUri, "csharp");
    }

    public static Node CreateWebViewAndMediaPanel()
    {
        var webView = new WebView
        {
            Html = SampleHtml,
            AutoFreezeOnOverlay = true,
            Height = 220f,
        };

        var mediaVideo = new Video
        {
            ShowControls = true,
            Stretch = VideoStretch.Uniform,
            Height = 180f,
        };

        var arcVideo = new VideoPlayer
        {
            Title = "AwA.Arc.Video.VideoPlayer (Simulated / AVFoundation)",
            ShowControls = true,
            Width = 420f,
            Height = 200f,
        };

        return new Div
        {
            Class = "flex flex-col gap-4 p-4",
            Children = { webView, mediaVideo, arcVideo },
        };
    }

    public static bool TryEnableNativeArcVideo() => ArcVideo.UseNativeBackend();
}
