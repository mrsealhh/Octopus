using System.Collections.ObjectModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Octopus.Acp.Dialects;
using Octopus.Acp.Process;
using Octopus.Agents;
using Octopus.App.AgentGui;
using Octopus.App.Composition;
using Octopus.App.Services;
using Octopus.Core.Agents;
using Octopus.Core.Projects;
using Octopus.Remote.Protocol;
using Octopus.Storage;
using StreamMark.Avalonia;
using StreamMark.Avalonia.Extensions;
using StreamMark.Avalonia.Rendering;
using TKCode.Arc;
using Xunit;

namespace Octopus.App.Tests;

public class AgentMarkdownLinksTests
{
    private static readonly string Root = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "octopus-links"));

    [Fact]
    public void FileUrlWithPercentEncodedNameResolvesToTheDecodedLocalPath()
    {
        var file = Path.Combine(Root, "design", "移动端会话界面 方案.html");
        var url = new Uri(file).AbsoluteUri;
        Assert.Contains("%E7%A7%BB", url);

        Assert.Equal(file, AgentMarkdownLinks.ResolvePath(url, null));
        Assert.Equal(LinkDecision.Allow, AgentMarkdownLinks.Services.Links.Evaluate(url, "移动端会话界面 方案.html"));
    }

    [Fact]
    public void RelativeAndAbsolutePathsResolveAgainstTheWorkingDirectory()
    {
        Assert.Equal(Path.Combine(Root, "src", "a b.cs"), AgentMarkdownLinks.ResolvePath("src/a%20b.cs#L3", Root));
        Assert.Equal(Path.Combine(Root, "x.md"), AgentMarkdownLinks.ResolvePath(Path.Combine(Root, "x.md"), "/elsewhere"));
        Assert.Null(AgentMarkdownLinks.ResolvePath("notes.md", null));
    }

    [Theory]
    [InlineData("https://example.com/a.html")]
    [InlineData("mailto:me@example.com")]
    [InlineData("#heading")]
    [InlineData("javascript:alert(1)")]
    [InlineData("file://server/share/a.txt")]
    public void WebLinksAnchorsAndRemoteFilesAreNotLocalPaths(string url) =>
        Assert.Null(AgentMarkdownLinks.ResolvePath(url, Root));

    [Fact]
    public void PolicyStillBlocksOtherSchemesAndRemoteFileHosts()
    {
        var links = AgentMarkdownLinks.Services.Links;
        Assert.Equal(LinkDecision.Block, links.Evaluate("javascript:alert(1)"));
        Assert.Equal(LinkDecision.Block, links.Evaluate("file://server/share/a.txt"));
        Assert.Equal(LinkDecision.Allow, links.Evaluate("https://example.com"));
    }

    [Theory]
    [InlineData("/C:/Users/ZJGC/Downloads/jd-gui-windows-1.6.6/jd-gui-windows-1.6.6/README.md")]
    [InlineData("C:/Users/ZJGC/Downloads/jd-gui-windows-1.6.6/jd-gui-windows-1.6.6/README.md")]
    [InlineData(@"C:\Users\ZJGC\Downloads\jd-gui-windows-1.6.6\jd-gui-windows-1.6.6\README.md")]
    [InlineData("file:///C:/Users/ZJGC/Downloads/jd-gui-windows-1.6.6/jd-gui-windows-1.6.6/README.md")]
    [InlineData("/C:/Users/ZJGC/Downloads/jd-gui-windows-1.6.6/jd-gui-windows-1.6.6/README.md#L12")]
    public void WindowsAbsolutePathsIncludingLeadingSlashFormResolveCleanlyAndAreAllowed(string url)
    {
        const string expected = @"C:\Users\ZJGC\Downloads\jd-gui-windows-1.6.6\jd-gui-windows-1.6.6\README.md";
        Assert.Equal(LinkDecision.Allow, AgentMarkdownLinks.Services.Links.Evaluate(url, "README.md"));
        Assert.Equal(expected, AgentMarkdownLinks.ResolvePath(url, Root));
    }

    [Fact]
    public void WindowsDrivePathWithPercentEncodingAndRelativeSegmentsNormalizesWithoutDuplicateDriveRoot()
    {
        const string url = "/C:/Users/ZJGC/My%20Downloads/a/../jd-gui/README.md";
        Assert.Equal(@"C:\Users\ZJGC\My Downloads\jd-gui\README.md", AgentMarkdownLinks.ResolvePath(url, @"D:\work"));
    }

    [AvaloniaFact]
    public void TimelineRoutesWindowsLeadingSlashLinkToLinkOpenRequestedAndLeavesHttpLinksAlone()
    {
        var timeline = new AgentTimelineView { WorkingDirectory = Root };
        var requested = new List<string>();
        timeline.LinkOpenRequested += (_, path) => requested.Add(path);

        var winArgs = new LinkClickedEventArgs(
            Markdown.LinkClickedEvent,
            timeline,
            "/C:/Users/ZJGC/Downloads/jd-gui-windows-1.6.6/jd-gui-windows-1.6.6/README.md",
            "README.md");
        timeline.RaiseEvent(winArgs);

        Assert.True(winArgs.Handled);
        Assert.Equal([@"C:\Users\ZJGC\Downloads\jd-gui-windows-1.6.6\jd-gui-windows-1.6.6\README.md"], requested);

        var webArgs = new LinkClickedEventArgs(
            Markdown.LinkClickedEvent,
            timeline,
            "https://example.com/docs",
            "docs");
        timeline.RaiseEvent(webArgs);

        Assert.False(webArgs.Handled);
        Assert.Single(requested);
    }

    [AvaloniaFact]
    public async Task ClickingRenderedWindowsMarkdownLinkInTimelineFiresLinkOpenRequestedForClickAndCtrlClick()
    {
        var turn = new AssistantTurnItem("opencode", "OpenCode", isReplay: false);
        turn.SyncFromRemote(new AcpEntryMessage
        {
            Id = "a-234",
            Kind = AcpEntryKinds.Assistant,
            IsStreaming = false,
            Blocks =
            [
                new AcpBlockMessage
                {
                    Id = "a-234-md",
                    Kind = AcpBlockKinds.Markdown,
                    Text = "已读完 [README.md](/C:/Users/ZJGC/Downloads/jd-gui-windows-1.6.6/jd-gui-windows-1.6.6/README.md)，主要内容：",
                    IsStreaming = false,
                },
            ],
        });

        var timeline = new AgentTimelineView
        {
            WorkingDirectory = Root,
            ItemsSource = new ObservableCollection<object> { turn },
        };
        var requested = new List<string>();
        timeline.LinkOpenRequested += (_, path) => requested.Add(path);

        var window = new Window { Width = 720, Height = 320, Content = timeline };
        window.Show();
        try
        {
            var deadline = DateTime.UtcNow.AddSeconds(5);
            TextSegmentView? segment = null;
            while (DateTime.UtcNow < deadline)
            {
                window.UpdateLayout();
                Dispatcher.UIThread.RunJobs();
                window.UpdateLayout();
                Dispatcher.UIThread.RunJobs(DispatcherPriority.Background);
                var mdView = timeline.GetVisualDescendants().OfType<MarkdownView>().FirstOrDefault();
                if (mdView is { Snapshot.Count: > 0, Bounds.Height: > 0 })
                {
                    segment = mdView.GetVisualDescendants().OfType<TextSegmentView>().FirstOrDefault(s => s.Bounds.Width > 0 && s.Bounds.Height > 0);
                    if (segment is not null) break;
                }
                await Task.Delay(20);
            }

            Assert.NotNull(segment);

            // Scan along the rendered line to locate the exact clickable link span ("README.md").
            Point? linkPointInWindow = null;
            var y = segment!.Bounds.Height / 2;
            for (var x = 4.0; x < segment.Bounds.Width - 2; x += 6.0)
            {
                var pt = segment.TranslatePoint(new Point(x, y), window)!.Value;
                requested.Clear();
                window.MouseDown(pt, MouseButton.Left);
                window.MouseUp(pt, MouseButton.Left);
                Dispatcher.UIThread.RunJobs();
                if (requested.Count > 0)
                {
                    linkPointInWindow = pt;
                    break;
                }
            }

            Assert.True(linkPointInWindow.HasValue, "Clicking rendered Windows leading-slash Markdown link never fired LinkOpenRequested");
            Assert.Equal([@"C:\Users\ZJGC\Downloads\jd-gui-windows-1.6.6\jd-gui-windows-1.6.6\README.md"], requested);

            // Ctrl+Left-Click (non-macOS convention) should also open the link when clicked cleanly (not as a double-click).
            if (!OperatingSystem.IsMacOS())
            {
                // Click elsewhere first so Avalonia headless does not treat the next press at the same point as a double-click.
                var neutralPt = new Point(2, 2);
                window.MouseDown(neutralPt, MouseButton.Left);
                window.MouseUp(neutralPt, MouseButton.Left);
                Dispatcher.UIThread.RunJobs();

                requested.Clear();
                window.MouseDown(linkPointInWindow.Value, MouseButton.Left, RawInputModifiers.Control);
                window.MouseUp(linkPointInWindow.Value, MouseButton.Left, RawInputModifiers.Control);
                Dispatcher.UIThread.RunJobs();
                Assert.Equal([@"C:\Users\ZJGC\Downloads\jd-gui-windows-1.6.6\jd-gui-windows-1.6.6\README.md"], requested);
            }
        }
        finally
        {
            window.Close();
            Dispatcher.UIThread.RunJobs();
        }
    }

    [AvaloniaFact]
    public void OpenToolFileOpensExistingFilePreviewAndReportsClearFeedbackForMissingFile()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "octopus-mdlink-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        var existingFile = Path.Combine(tempDir, "README.md");
        File.WriteAllText(existingFile, "# Hello");
        var missingFile = Path.Combine(tempDir, "does-not-exist.md");

        try
        {
            var project = new Project { Name = "LinkTest", Path = tempDir };
            var item = new ProjectItem { Kind = ProjectItemKind.Agent, AgentId = "opencode", Title = "Test" };
            project.Items.Add(item);

            var catalog = AppHost.Get<IAgentCatalog>();
            var opener = new RecordingFileOpener();
            using var vm = new AgentGuiTabViewModel(
                project,
                item,
                catalog.Find("opencode")!,
                AppHost.Get<ISettingsStore>(),
                AppHost.Get<IAgentScanner>(),
                AppHost.Get<IAgentCommandCompiler>(),
                AppHost.Get<AcpLaunchResolver>(),
                AppHost.Get<FakeAcpSessionFactory>(),
                AppHost.Get<AcpDialectRegistry>(),
                AppHost.Get<IProjectService>(),
                opener);

            // Existing file opens preview cleanly.
            vm.OpenToolFile(existingFile);
            Assert.Equal([existingFile], opener.OpenedFiles);
            Assert.Null(vm.LastFileOpenError);

            // Existing file with :line:column suffix opens preview and forwards line/column coordinates (#267).
            vm.OpenToolFile(existingFile + ":12:4");
            Assert.Equal(2, opener.OpenedFiles.Count);
            Assert.Equal(existingFile, opener.OpenedFiles[1]);
            Assert.Equal((existingFile, 12, 4), opener.OpenedTargets[1]);
            Assert.Null(vm.LastFileOpenError);

            // Existing file with #L fragment also opens preview and forwards line coordinate (#267).
            vm.OpenToolFile(existingFile + "#L27-L30");
            Assert.Equal(3, opener.OpenedFiles.Count);
            Assert.Equal((existingFile, 27, null), opener.OpenedTargets[2]);
            Assert.Null(vm.LastFileOpenError);

            // Missing file does not crash, does not open a broken tab, and records clear feedback.
            vm.OpenToolFile(missingFile);
            Assert.Equal(3, opener.OpenedFiles.Count);
            Assert.False(string.IsNullOrWhiteSpace(vm.LastFileOpenError));
            Assert.Contains("does-not-exist.md", vm.LastFileOpenError, StringComparison.Ordinal);

            // Directory path does not crash and reports feedback.
            vm.OpenToolFile(tempDir);
            Assert.Equal(3, opener.OpenedFiles.Count);
            Assert.False(string.IsNullOrWhiteSpace(vm.LastFileOpenError));
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    [Theory]
    [InlineData("src/Program.cs#L42", 42, null)]
    [InlineData("src/Program.cs#L42-L50", 42, null)]
    [InlineData("src/Program.cs#L42C7", 42, 7)]
    [InlineData("src/Program.cs#42:9", 42, 9)]
    [InlineData("src/Program.cs:42", 42, null)]
    [InlineData("src/Program.cs:42:11", 42, 11)]
    [InlineData("/C:/Users/Alice/app/Program.cs#L18", 18, null)]
    [InlineData("C:/Users/Alice/app/Program.cs:25:3", 25, 3)]
    public void ResolveTargetExtractsLineAndColumnFromFragmentsAndColonSuffixes(string url, int expectedLine, int? expectedCol)
    {
        var target = AgentMarkdownLinks.ResolveTarget(url, Root);
        Assert.NotNull(target);
        Assert.Equal(expectedLine, target.Value.Line);
        Assert.Equal(expectedCol, target.Value.Column);
        Assert.EndsWith("Program.cs", target.Value.Path, StringComparison.Ordinal);
    }

    [AvaloniaFact]
    public void OpenMarkdownLinkRoutesLocalHtmlToWebPreviewAndKeepsLineTargetsAndNonHtmlInCodeViewer()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "octopus-mdhtml-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        var htmlFile = Path.Combine(tempDir, "prototype.html");
        var htmFile = Path.Combine(tempDir, "report.HTM");
        var mdFile = Path.Combine(tempDir, "notes.md");
        File.WriteAllText(htmlFile, "<!doctype html><h1>Preview</h1>");
        File.WriteAllText(htmFile, "<!doctype html><h1>HTM</h1>");
        File.WriteAllText(mdFile, "# Notes");

        try
        {
            var project = new Project { Name = "HtmlLinkTest", Path = tempDir };
            var item = new ProjectItem { Kind = ProjectItemKind.Agent, AgentId = "opencode", Title = "Test" };
            project.Items.Add(item);

            var catalog = AppHost.Get<IAgentCatalog>();
            var opener = new RecordingFileOpener();
            using var vm = new AgentGuiTabViewModel(
                project,
                item,
                catalog.Find("opencode")!,
                AppHost.Get<ISettingsStore>(),
                AppHost.Get<IAgentScanner>(),
                AppHost.Get<IAgentCommandCompiler>(),
                AppHost.Get<AcpLaunchResolver>(),
                AppHost.Get<FakeAcpSessionFactory>(),
                AppHost.Get<AcpDialectRegistry>(),
                AppHost.Get<IProjectService>(),
                opener);

            // Plain HTML/HTM Markdown links open in built-in WebView preview.
            vm.OpenMarkdownLink(htmlFile);
            vm.OpenMarkdownLink(htmFile);
            Assert.Equal([htmlFile, htmFile], opener.OpenedWebPreviews);
            Assert.Empty(opener.OpenedFiles);

            // HTML link with explicit line coordinate opens source file at that line.
            vm.OpenMarkdownLink(htmlFile, line: 12, column: 3);
            Assert.Equal(2, opener.OpenedWebPreviews.Count);
            Assert.Equal([htmlFile], opener.OpenedFiles);
            Assert.Equal((htmlFile, 12, 3), opener.OpenedTargets[0]);

            // Non-HTML Markdown link still opens normal file viewer.
            vm.OpenMarkdownLink(mdFile);
            Assert.Equal(2, opener.OpenedWebPreviews.Count);
            Assert.Equal([htmlFile, mdFile], opener.OpenedFiles);

            // Direct tool-file open (not a Markdown link) keeps opening HTML in source viewer.
            vm.OpenToolFile(htmlFile);
            Assert.Equal(2, opener.OpenedWebPreviews.Count);
            Assert.Equal(3, opener.OpenedFiles.Count);
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    private sealed class RecordingFileOpener : IItemOpener
    {
        public List<string> OpenedFiles { get; } = [];
        public List<string> OpenedWebPreviews { get; } = [];
        public List<(string Path, int? Line, int? Column)> OpenedTargets { get; } = [];

        public ProjectItem? OpenTerminal(string? workspaceId = null, string? workingDirectory = null) => null;
        public ProjectItem? OpenAgent(string agentId, AgentLaunchOptions? launch = null, string? workspaceId = null, string? workingDirectory = null, string? parentItemId = null) => null;
        public ProjectItem? OpenFile(string path) => OpenFile(path, null, null);
        public ProjectItem? OpenFile(string path, int? line, int? column = null)
        {
            OpenedFiles.Add(path);
            OpenedTargets.Add((path, line, column));
            return new ProjectItem { Kind = ProjectItemKind.File, FilePath = path, Title = Path.GetFileName(path) };
        }
        public ProjectItem? OpenWebPreview(string urlOrHtmlPath, bool splitRight = false)
        {
            OpenedWebPreviews.Add(urlOrHtmlPath);
            return new ProjectItem { Kind = ProjectItemKind.WebPreview, PreviewFilePath = urlOrHtmlPath, Title = Path.GetFileName(urlOrHtmlPath) };
        }
        public Task<ProjectItem?> OpenRemoteFileAsync(string remotePath) => Task.FromResult<ProjectItem?>(null);
        public ProjectItem? OpenView(string viewId, string title, PluginViewState? state = null) => null;
        public Task<ProjectItem?> PickAndOpenFileAsync(string? workspaceId = null) => Task.FromResult<ProjectItem?>(null);
        public Task<Project?> PickAndAddProjectAsync() => Task.FromResult<Project?>(null);
        public ProjectItem? OpenDefaultAgent(string? workspaceId = null, AgentLaunchOptions? launch = null) => null;
        public ProjectItem? OpenRunConfiguration(ProjectRunConfiguration configuration, string? workspaceId = null, IReadOnlyDictionary<string, string>? resolvedEnvironment = null) => null;
    }
}
