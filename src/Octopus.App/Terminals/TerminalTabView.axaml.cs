using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.VisualTree;
using Octopus.App.Composition;
using Octopus.App.Explorer.Files;
using Octopus.App.Localization;
using Octopus.App.Preview;
using Octopus.App.Remote;
using Octopus.App.Services;
using Octopus.App.Workspace;
using Octopus.Platform;
using Octopus.Terminal.Avalonia;
using TKCode.Arc;

namespace Octopus.App.Terminals;

public partial class TerminalTabView : UserControl, ITabContent
{
    public TerminalTabView()
    {
        InitializeComponent();
        Terminal.ExitedMessageFormat = AppLangResources.Get(AppLangResourceKind.TerminalExited);
        var search = new TerminalSearchBar();
        search.Attach(Terminal);
        Terminal.SearchBar = search;
        Terminal.PasteConfirmer = (_, preview) => PasteConfirmation.ShowAsync(this, preview);
        Terminal.LinkActivatedDetails += OnLinkActivatedDetails;
        Terminal.PathActivated += OnPathActivated;
        Terminal.LinkExited += OnLinkExited;
        Terminal.StartFailed += OnStartFailed;
        Terminal.CommandBlockContextRequested += OnCommandBlockContextRequested;
        // Every run of the process (the first one and each restart) begins the connection's progress.
        Terminal.PropertyChanged += (_, e) =>
        {
            if (e.Property == TerminalControl.IsRunningProperty && Terminal.IsRunning) Model?.Connect?.Begin();
        };
        // The session's name and its spinner travel in the terminal title (OSC 0/2).
        Terminal.TitleChanged += (_, title) =>
        {
            if (Model is { } model)
            {
                AppHost.Get<Activity.IItemActivityService>().ReportTitle(model.Item.Id, title);
            }
        };
    }

    private static void OnLinkActivatedDetails(object? sender, TerminalLinkActivatedEventArgs e)
    {
        if (!e.ForceExternal && e.Url.StartsWith("file:", StringComparison.OrdinalIgnoreCase)
            && AgentGui.AgentMarkdownLinks.ResolveTarget(e.Url, null) is { } fileTarget
            && File.Exists(fileTarget.Path))
        {
            var opener = AppHost.Get<Services.IItemOpener>();
            if (fileTarget.Line is null && PreviewUrlPolicy.IsHtmlFilePath(fileTarget.Path)
                && opener.OpenWebPreview(fileTarget.Path) is not null)
            {
                return;
            }
            if (opener.OpenFile(fileTarget.Path, fileTarget.Line, fileTarget.Column) is not null)
            {
                return;
            }
        }
        if (!e.ForceExternal && PreviewUrlPolicy.IsLoopback(e.Url))
        {
            var opened = AppHost.Get<Services.IItemOpener>().OpenWebPreview(e.Url);
            if (opened is not null)
            {
                return;
            }
        }
        AppHost.Get<IFileOpener>().OpenUrl(e.Url);
    }

    private void OnCommandBlockContextRequested(object? sender, Octopus.Terminal.Avalonia.CommandBlocks.TerminalCommandBlock block)
    {
        var menu = new MenuFlyout();
        var copyItem = new MenuItem { Header = Plugins.PluginText.Get("复制本块输出", "Copy block output") };
        copyItem.Click += (_, _) => _ = Terminal.CopyBlockOutputAsync(block.Id);
        menu.Items.Add(copyItem);

        if (!string.IsNullOrWhiteSpace(block.CommandLine))
        {
            var rerunItem = new MenuItem { Header = Plugins.PluginText.Get("重跑此命令", "Rerun command") };
            rerunItem.Click += (_, _) => Terminal.RerunCommandBlock(block.Id);
            menu.Items.Add(rerunItem);
        }

        if (block.OutputStartRow is not null)
        {
            var foldItem = new MenuItem
            {
                Header = block.IsCollapsed
                    ? Plugins.PluginText.Get("展开此块输出", "Expand block output")
                    : Plugins.PluginText.Get("折叠此块输出", "Collapse block output"),
            };
            foldItem.Click += (_, _) => Terminal.ToggleCommandBlockCollapse(block.Id);
            menu.Items.Add(foldItem);
        }

        var searchItem = new MenuItem { Header = Plugins.PluginText.Get("在块内搜索", "Search in block") };
        searchItem.Click += (_, _) => Terminal.SearchInCommandBlock(block.Id);
        menu.Items.Add(searchItem);

        menu.Items.Add(new Separator());
        var jumpFailed = new MenuItem { Header = Plugins.PluginText.Get("跳到上一条失败命令", "Jump to previous failed command") };
        jumpFailed.Click += (_, _) => Terminal.JumpToPreviousFailedCommand();
        menu.Items.Add(jumpFailed);

        menu.ShowAt(Terminal, showAtPointer: true);
    }

    /// <summary>A file goes to a tab of the workspace, a folder to the system's file manager.</summary>
    private void OnPathActivated(object? sender, TerminalPathActivatedEventArgs e)
    {
        if (Directory.Exists(e.Path))
        {
            AppHost.Get<IFileOpener>().Reveal(e.Path);
            return;
        }
        var opener = AppHost.Get<Services.IItemOpener>();
        if (e.Line is null && PreviewUrlPolicy.IsHtmlFilePath(e.Path) && File.Exists(e.Path)
            && opener.OpenWebPreview(e.Path) is not null)
        {
            return;
        }
        opener.OpenFile(e.Path, e.Line, e.Column);
    }

    private TerminalTabViewModel? _boundModel;
    private CancellationTokenSource? _dropUploadCts;
    private TerminalTabViewModel? Model => DataContext as TerminalTabViewModel;

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        _boundModel?.PropertyChanged -= OnModelPropertyChanged;
        _boundModel = null;
        ApplyFont();
        if (Model is { } model)
        {
            _boundModel = model;
            model.PropertyChanged += OnModelPropertyChanged;
            ConfigureDropHandling(model);
        }
        else
        {
            Terminal.DropOverlayHint = null;
            Terminal.ExternalFileDropHandler = null;
        }
    }

    private void ConfigureDropHandling(TerminalTabViewModel model)
    {
        if (model.IsRemoteTerminal)
        {
            Terminal.DropOverlayHint = AppLangResources.Get(AppLangResourceKind.TerminalRemoteDropHint);
            Terminal.ExternalFileDropHandler = paths => HandleRemoteFileDropAsync(model, paths);
        }
        else
        {
            Terminal.DropOverlayHint = null;
            Terminal.ExternalFileDropHandler = null;
        }
    }

    private async Task<bool> HandleRemoteFileDropAsync(TerminalTabViewModel model, IReadOnlyList<string> localPaths)
    {
        var window = TopLevel.GetTopLevel(this) as Window;
        var targetDir = model.RemoteUploadDirectory;
        var tree = AppHost.Get<RemoteProjectAccess>().TreeOf(model.Project, targetDir);
        if (tree is null || string.IsNullOrWhiteSpace(targetDir))
        {
            if (window is not null)
            {
                Toast.Show(window, AppLangResources.Get(AppLangResourceKind.TerminalRemoteDropUnavailable), ToastKind.Warning, null, null!, TimeSpan.FromSeconds(5), "terminal-remote-drop");
            }
            return false;
        }

        var dialogs = AppHost.Get<IDialogService>();
        var confirmed = await dialogs.ConfirmAsync(
            AppLangResources.Get(AppLangResourceKind.TerminalRemoteDropTitle),
            AppLangResources.Format(AppLangResourceKind.TerminalRemoteDropBody, localPaths.Count, targetDir),
            AppLangResources.Get(AppLangResourceKind.TerminalRemoteDropConfirm));
        if (!confirmed || !this.IsAttachedToVisualTree()) return false;

        if (_dropUploadCts is null || _dropUploadCts.IsCancellationRequested)
        {
            _dropUploadCts?.Dispose();
            _dropUploadCts = new CancellationTokenSource();
        }
        var ct = _dropUploadCts.Token;

        var uploader = AppHost.Get<FileUploadService>();
        try
        {
            var result = await uploader.UploadAsync(
                localPaths,
                targetDir,
                tree,
                isRemote: true,
                (fileName, folder, hasMore) => dialogs.AskFileConflictAsync(fileName, folder, hasMore),
                progress: null,
                ct);

            if (result.TopLevelTargetPaths.Count > 0 && (result.UploadedCount > 0 || result.CreatedDirectoryCount > 0))
            {
                var remoteIsWindows = FileUploadService.IsWindowsPath(targetDir);
                Terminal.DropPaths(result.TopLevelTargetPaths, isWindows: remoteIsWindows);
            }

            if (window is not null)
            {
                if (result.WasCancelled)
                {
                    Toast.Show(window, AppLangResources.Format(AppLangResourceKind.ExplorerUploadCancelled, result.UploadedCount, result.TotalFiles), ToastKind.Warning, null, null!, TimeSpan.FromSeconds(4), "terminal-remote-drop");
                }
                else if (result.Failures.Count > 0)
                {
                    Toast.Show(window, AppLangResources.Format(AppLangResourceKind.ExplorerUploadFailed, result.Failures[0].Message), ToastKind.Error, null, null!, TimeSpan.FromSeconds(6), "terminal-remote-drop");
                }
                else if (result.SkippedCount > 0)
                {
                    var kind = result.UploadedCount == 0 && result.CreatedDirectoryCount == 0 ? ToastKind.Warning : ToastKind.Success;
                    Toast.Show(window, AppLangResources.Format(AppLangResourceKind.ExplorerUploadDoneWithSkipped, result.UploadedCount, result.SkippedCount), kind, null, null!, TimeSpan.FromSeconds(4), "terminal-remote-drop");
                }
                else if (result.UploadedCount > 0 || result.CreatedDirectoryCount > 0)
                {
                    var count = result.UploadedCount > 0 ? result.UploadedCount : result.CreatedDirectoryCount;
                    Toast.Show(window, AppLangResources.Format(AppLangResourceKind.ExplorerUploadDone, count, targetDir), ToastKind.Success, null, null!, TimeSpan.FromSeconds(4), "terminal-remote-drop");
                }
            }
            return result.UploadedCount > 0 || result.CreatedDirectoryCount > 0;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
        catch (Exception e)
        {
            if (window is not null)
            {
                Toast.Show(window, AppLangResources.Format(AppLangResourceKind.ExplorerUploadFailed, e.Message), ToastKind.Error, null, null!, TimeSpan.FromSeconds(6), "terminal-remote-drop");
            }
            return false;
        }
    }

    private void CancelDropUploads()
    {
        var cts = Interlocked.Exchange(ref _dropUploadCts, null);
        if (cts is null) return;
        try { cts.Cancel(); }
        catch (ObjectDisposedException) { }
        cts.Dispose();
    }

    private void OnModelPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs args)
    {
        if (args.PropertyName == nameof(TerminalTabViewModel.TerminalFontFamily))
        {
            ApplyFont();
        }
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        // First time on screen: only now does the process start (a restored tab that is never shown never runs).
        if (_isHostVisible)
        {
            EnsureStarted();
        }
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        CancelDropUploads();
    }

    internal void EnsureStarted(bool startWhenHidden = false)
    {
        if (startWhenHidden) _startWhenHidden = true;
        if (Model is { Started: false } model)
        {
            model.Started = true;
            // The files of a terminal on another machine are not on this computer: its paths are not links.
            Terminal.PathLinksEnabled = model.Connect is null && !model.IsMirror;
            Terminal.IsMirror = model.IsMirror;
            Terminal.Start(
                leaseId =>
                {
                    var launch = model.TryCreateLaunch(leaseId: leaseId);
                    if (launch is not null)
                    {
                        _startedAt = Environment.TickCount64;
                    }
                    else
                    {
                        var err = model.Error is { Length: > 0 } message
                            ? $"Terminal failed to start: {message}"
                            : "Terminal failed to start.";
                        NotifyCollabAborted(model.Item.Id, err);
                    }
                    return launch;
                },
                model.Factory,
                model.Sessions,
                model.Item.Id,
                _startWhenHidden);
            return;
        }
        if (startWhenHidden && Model is { Started: true } existing && !Terminal.IsRunning && existing.Sessions?.Find(existing.Item.Id) is null)
        {
            Terminal.EnsureStartedWhenHidden();
        }
    }

    private void OnStartFailed(object? sender, Exception ex)
    {
        Services.StartupTrace.LogException("terminal:start-failed", ex);
        if (Model is { } failed)
        {
            AppHost.Get<Activity.IItemActivityService>().ReportExit(failed.Item.Id);
            AppHost.Get<Activity.ISubagentService>().ReportExit(failed.Item.Id);
            NotifyCollabAborted(failed.Item.Id, $"Terminal failed to start: {ex.Message}");
        }
    }

    /// <summary>How soon a failed "continue the last session" counts as "there was nothing to continue".</summary>
    public static readonly TimeSpan ResumeFailureWindow = TimeSpan.FromSeconds(15);

    private long _startedAt;
    private bool _startWhenHidden;
    private bool _isHostVisible = true;

    /// <summary>
    /// A restored agent is started with its "continue" argument. Where no session exists (the tab was opened and
    /// closed without a conversation) the agent exits at once with an error: it is then started fresh, once, instead
    /// of leaving a dead tab whose restart would fail the same way.
    /// </summary>
    private void OnLinkExited(object? sender, TerminalLinkExitedEventArgs e)
    {
        var code = e.ExitCode;
        Services.CrashBreadcrumbs.Record("terminal:exit", $"code={code?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "null"} current={e.IsCurrentLink}");
        var reason = Collab.CollabTerminalExit.Describe(new Octopus.Core.Terminals.TerminalExit(e.ExitCode, null));
        if (!e.IsCurrentLink)
        {
            if (Model is { } staleModel && !string.IsNullOrWhiteSpace(e.LinkId))
            {
                NotifyCollabAborted(staleModel.Item.Id, reason, Collab.CollabExitReasons.ProcessExited, onlyOwnerLinkId: e.LinkId);
            }
            return;
        }
        Model?.Connect?.Ended(code);
        if (Model is { } exited)
        {
            AppHost.Get<Activity.IItemActivityService>().ReportExit(exited.Item.Id);
            AppHost.Get<Activity.ISubagentService>().ReportExit(exited.Item.Id);
        }
        if (Model is { Resumed: true } model
            && code is not (null or 0)
            && Environment.TickCount64 - _startedAt <= ResumeFailureWindow.TotalMilliseconds)
        {
            NotifyCollabAborted(model.Item.Id, reason, Collab.CollabExitReasons.ProcessExited);
            // Clear any stale saved session id so the next restart does not hit the same dead session again.
            if (!string.IsNullOrWhiteSpace(model.Item.Launch?.SessionId))
            {
                AppHost.Get<Services.IProjectService>().SetItemSessionId(model.Item.Id, null, isAcp: false);
            }
            Terminal.Start(
                leaseId =>
                {
                    var launch = model.TryCreateLaunch(allowResume: false, leaseId: leaseId);
                    if (launch is not null)
                    {
                        _startedAt = Environment.TickCount64;
                    }
                    else
                    {
                        var err = model.Error is { Length: > 0 } message
                            ? $"Terminal failed to start: {message}"
                            : "Terminal failed to start.";
                        NotifyCollabAborted(model.Item.Id, err);
                    }
                    return launch;
                },
                model.Factory,
                model.Sessions,
                model.Item.Id,
                _startWhenHidden);
            return;
        }
        if (Model is { } ended)
        {
            NotifyCollabAborted(ended.Item.Id, reason, Collab.CollabExitReasons.ProcessExited);
        }
    }

    private static void NotifyCollabAborted(string itemId, string reason, string? exitReason = null, string? onlyOwnerLinkId = null)
    {
        var collab = AppHost.Services.GetService(typeof(Collab.ICollabCoordinator)) as Collab.ICollabCoordinator;
        var ownerLinks = !string.IsNullOrWhiteSpace(onlyOwnerLinkId)
            ? new HashSet<string>(StringComparer.Ordinal) { onlyOwnerLinkId }
            : null;
        collab?.NotifySessionAborted(itemId, reason, failed: true, onlyOwnerLinkIds: ownerLinks,
            exitReason: exitReason, kind: Collab.CollabAbortKind.ProcessExit);
    }

    internal static FontFamily? TryParseFontFamily(string? family)
    {
        if (string.IsNullOrWhiteSpace(family))
        {
            return null;
        }
        try
        {
            var parsed = new FontFamily(family.Trim());
            return !string.IsNullOrWhiteSpace(parsed.Name) && parsed.FamilyNames.Count > 0 ? parsed : null;
        }
        catch (Exception ex) when (ex is ArgumentException or FormatException or UriFormatException)
        {
            return null;
        }
    }

    private void ApplyFont()
    {
        if (TryParseFontFamily(Model?.TerminalFontFamily) is { } font)
        {
            Terminal.FontFamily = font;
        }
        else
        {
            Terminal.ClearValue(TerminalControl.FontFamilyProperty);
        }
    }

    public Task<bool> HasRunningChildAsync() => Terminal.HasRunningChildAsync();

    public Task<bool> HasLiveSessionAsync() => Task.FromResult(Terminal.IsRunning);

    public Task CloseAsync()
    {
        CancelDropUploads();
        return Terminal.CloseAsync();
    }

    public Task RestartAsync() => Terminal.RestartAsync();

    public void FocusContent() => Terminal.FocusTerminal();

    public void SetHostVisible(bool visible)
    {
        if (_isHostVisible == visible)
        {
            return;
        }
        _isHostVisible = visible;
        if (!visible)
        {
            Terminal.SetHostVisible(false);
            if (Model is { } hiddenModel)
            {
                hiddenModel.Sessions?.Find(hiddenModel.Item.Id)?.SetVisible(false);
            }
            return;
        }
        Terminal.SetHostVisible(true);
        if (this.IsAttachedToVisualTree() && IsVisible)
        {
            EnsureStarted();
            if (Model is { } shownModel)
            {
                shownModel.Sessions?.Find(shownModel.Item.Id)?.SetVisible(true);
            }
            Terminal.InvalidateVisual();
        }
    }

    internal void TrimVisualCaches() => Terminal.TrimVisualCaches();
}
