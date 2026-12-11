using System.Globalization;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Octopus.Mobile.Common;
using Octopus.Mobile.Localization;
using Octopus.Mobile.Shell;
using Octopus.Mobile.Workspace;

namespace Octopus.Mobile.Files;

/// <summary>One line of a file as the viewer shows it.</summary>
public sealed record FileLine(string Number, string Text);

/// <summary>
/// Full mobile file viewer &amp; code/Markdown editor for a file on the host:
/// previews images (with pinch/button zoom), renders Markdown (with live preview toggle),
/// shows source/text files with line numbers, and supports full in-place editing with atomic save,
/// quick coding accessory keys, rename, copy, download, and delete.
/// </summary>
public sealed partial class FileViewerViewModel : ObservableObject, IDisposable
{
    /// <summary>The largest text file read/edited: the protocol carries it in 256 KB pieces, and a phone has no use for more.</summary>
    public const long MaxBytes = 1024 * 1024;

    /// <summary>The largest image file read for mobile preview (10 MB).</summary>
    public const long MaxImageBytes = 10 * 1024 * 1024;

    /// <summary>Longest decoded image side kept in memory on mobile so high-res photos never OOM.</summary>
    public const int MaxDecodedImageSide = 2048;

    /// <summary>More lines than this are counted but not shown, so that a log does not freeze the page.</summary>
    public const int MaxLines = 5000;

    /// <summary>A longer line is cut (minified files).</summary>
    public const int MaxLineLength = 1000;

    private readonly IRemoteWorkspace _workspace;
    private readonly INavigator _navigator;
    private readonly Action<Uri> _openBrowser;
    private readonly bool _openInEditMode;
    private CancellationTokenSource? _downloadCts;
    private string _savedText = "";
    private bool _hasLoadedText;
    private bool _disposed;
    private bool _loadFailed;
    private bool _pendingExitAfterDiscard;

    /// <summary>Supplies the page's <see cref="TopLevel"/> for platform save pickers &amp; clipboard; set by <see cref="FileViewerPage"/>.</summary>
    public Func<TopLevel?>? TopLevelProvider { get; set; }

    /// <summary>Raised with a short feedback line after save, download, rename, copy, or failure.</summary>
    public event Action<string>? ToastRequested;

    /// <summary>Raised when text should be copied to the device clipboard.</summary>
    public event Action<string>? CopyTextRequested;

    /// <summary>Raised when the quick-edit accessory toolbar wants to insert a snippet at the editor caret.</summary>
    public event Action<string>? InsertSnippetRequested;

    /// <param name="location">Where the file is, for the line under its name ("src/Auth"); the folder of its path when null.</param>
    public FileViewerViewModel(
        RemoteProject project,
        string path,
        string? location,
        IRemoteWorkspace workspace,
        INavigator navigator,
        Action<Uri>? openBrowser = null,
        bool openInEditMode = false)
    {
        Project = project;
        Path = path;
        _workspace = workspace;
        _navigator = navigator;
        _openBrowser = openBrowser ?? MobileHost.OpenBrowser;
        _openInEditMode = openInEditMode;
        Title = FilesViewModel.NameOf(path);
        Location = location ?? FilesViewModel.NameOf(path[..Math.Max(0, path.Length - Title.Length)]);
        MarkdownImageContext = new MobileMarkdownImageContext(workspace, project, MobileFileLinks.ParentDirectoryOf(path) ?? project.Path);
        Lines = [];
    }

    public RemoteProject Project { get; }
    [ObservableProperty] public partial string Path { get; private set; }
    [ObservableProperty] public partial string Title { get; private set; }
    public string Location { get; }
    public MobileMarkdownImageContext MarkdownImageContext { get; }

    [ObservableProperty] public partial IReadOnlyList<FileLine> Lines { get; private set; }
    [ObservableProperty] public partial bool IsLoading { get; private set; }
    /// <summary>Why there is no preview: non-image binary, too large, corrupt image, or host error.</summary>
    [ObservableProperty] public partial string? Message { get; private set; }
    [ObservableProperty] public partial string? CappedText { get; private set; }
    [ObservableProperty] public partial int LineCount { get; private set; }
    [ObservableProperty] public partial bool IsWrapped { get; set; }

    // Full Editor state
    [ObservableProperty] public partial bool IsEditing { get; private set; }
    [ObservableProperty] public partial bool IsSaving { get; private set; }
    [ObservableProperty] public partial string EditorText { get; set; } = "";
    [ObservableProperty] public partial bool IsDiscardConfirmOpen { get; set; }

    // File actions (Menu / Rename / Delete)
    [ObservableProperty] public partial bool IsFileMenuOpen { get; set; }
    [ObservableProperty] public partial bool IsRenameSheetOpen { get; set; }
    [ObservableProperty] public partial string RenameNewName { get; set; } = "";
    [ObservableProperty] public partial string? RenameError { get; set; }
    [ObservableProperty] public partial bool IsDeleteConfirmOpen { get; set; }
    [ObservableProperty] public partial bool IsMutating { get; private set; }

    // Image preview state
    [ObservableProperty] public partial Bitmap? ImageBitmap { get; private set; }
    [ObservableProperty] public partial MobileImageViewport? ImageViewport { get; private set; }
    [ObservableProperty] public partial bool IsImage { get; private set; }
    [ObservableProperty] public partial int ImageWidth { get; private set; }
    [ObservableProperty] public partial int ImageHeight { get; private set; }
    [ObservableProperty] public partial string? ImageFormatName { get; private set; }
    [ObservableProperty] public partial long FileSizeBytes { get; private set; }
    [ObservableProperty] public partial double ZoomScale { get; private set; } = 1.0;

    // Download state
    [ObservableProperty] public partial bool IsDownloading { get; private set; }
    [ObservableProperty] public partial string? DownloadingLabel { get; private set; }
    [ObservableProperty] public partial double DownloadProgress { get; private set; }

    // Markdown preview state
    [ObservableProperty] public partial bool IsMarkdownFile { get; private set; }
    [ObservableProperty] public partial bool IsMarkdownPreview { get; set; }
    [ObservableProperty] public partial string? MarkdownText { get; private set; }

    public bool HasMessage => Message is not null;
    public bool IsCapped => CappedText is not null && ShowCodeLines;
    public bool ShowImage => IsImage && !HasMessage && ImageBitmap is not null;
    public bool IsZoomFit => ImageViewport?.IsFit ?? true;
    public bool CanZoomIn => ImageViewport?.CanZoomIn ?? false;
    public bool CanZoomOut => ImageViewport?.CanZoomOut ?? false;
    public string ZoomLabel => IsZoomFit
        ? MobileLangResources.Get(MobileLangResourceKind.FileImageZoomFit)
        : $"{(int)Math.Round(ZoomScale * 100)}%";

    public bool CanEdit => !IsLoading && !IsImage && !HasMessage && _hasLoadedText && _workspace.SupportsFiles(Project.Host);
    public bool ShowEditButton => CanEdit && !IsEditing;
    public bool IsDirty => IsEditing && !string.Equals(EditorText, _savedText, StringComparison.Ordinal);
    public bool CanSave => IsEditing && IsDirty && !IsSaving;
    public bool ShowEditor => IsEditing && !ShowMarkdownPreview;
    public bool ShowMarkdownPreview => !IsImage && !HasMessage && IsMarkdownFile && IsMarkdownPreview;
    public bool ShowCodeLines => !IsImage && !HasMessage && !IsEditing && !ShowMarkdownPreview;
    public bool ShowWrapButton => !IsImage && !ShowMarkdownPreview;
    public bool ShowPreviewToggle => !IsImage && !HasMessage && IsMarkdownFile;
    public bool ShowViewToolbar => !IsEditing;
    public bool ShowEditToolbar => IsEditing;
    public bool CanDownload => !IsDownloading && !_loadFailed && _workspace.SupportsFiles(Project.Host);
    public bool CanCopyContent => _hasLoadedText && !IsImage && !HasMessage;
    public bool CanManageFile => !IsLoading && !_loadFailed && _workspace.SupportsFiles(Project.Host);
    public bool ShowMessageDownloadButton => HasMessage && !_loadFailed && _workspace.SupportsFiles(Project.Host);
    public bool ShowRetryButton => HasMessage && _loadFailed && !IsLoading;
    public bool HasRenameError => !string.IsNullOrEmpty(RenameError);

    public string EditorStatsText
    {
        get
        {
            var text = EditorText ?? "";
            var lines = text.Length == 0 ? 0 : text.Count(c => c == '\n') + 1;
            return MobileLangResources.Format(MobileLangResourceKind.FileEditorStats, lines, text.Length);
        }
    }

    public string DiscardConfirmBody => MobileLangResources.Format(MobileLangResourceKind.FileDiscardConfirmBody, Title);
    public string DeleteConfirmTitle => MobileLangResources.Format(MobileLangResourceKind.FilesDeleteConfirmTitle, Title);

    public string LocationText => Location;

    public string MetaText
    {
        get
        {
            if (IsImage && ImageWidth > 0 && ImageHeight > 0)
            {
                return string.Join(" · ", new[]
                {
                    ImageFormatName,
                    $"{ImageWidth}×{ImageHeight}",
                    FileSizeBytes > 0 ? CodeLines.Size(FileSizeBytes) : null,
                }.Where(part => !string.IsNullOrEmpty(part)));
            }
            if (IsEditing)
            {
                var badge = IsDirty
                    ? MobileLangResources.Get(MobileLangResourceKind.FileUnsavedBadge)
                    : MobileLangResources.Get(MobileLangResourceKind.FileEditingBadge);
                return $"{badge} · {EditorStatsText}";
            }
            return string.Join(" · ", new[]
            {
                MobileLangResources.Get(MobileLangResourceKind.FileReadOnly),
                LineCount > 0 ? string.Format(MobileLangResources.Get(MobileLangResourceKind.FileLineCount), LineCount) : null,
            }.Where(part => !string.IsNullOrEmpty(part)));
        }
    }

    public bool HasMetaText => !string.IsNullOrEmpty(MetaText);

    /// <summary>Under the title: where the file is, state, and its dimensions/size or line count once read.</summary>
    public string Subtitle => string.Join(" · ", new[] { LocationText, MetaText }.Where(part => !string.IsNullOrEmpty(part)));

    /// <summary>The width of the number column: as many digits as the last line number has.</summary>
    public double NumberWidth => CodeLines.NumberWidth(LineCount);
    public TextWrapping Wrapping => IsWrapped ? TextWrapping.Wrap : TextWrapping.NoWrap;
    public ScrollBarVisibility HorizontalScroll => IsWrapped ? ScrollBarVisibility.Disabled : ScrollBarVisibility.Auto;

    [RelayCommand]
    private async Task RetryAsync()
    {
        if (IsLoading || _disposed) return;
        _loadFailed = false;
        Message = null;
        await LoadAsync();
    }

    public async Task LoadAsync()
    {
        _loadFailed = false;
        IsLoading = true;
        OnPropertyChanged(nameof(ShowRetryButton));
        try
        {
            if (MobileFileLinks.IsImageExtension(Path))
            {
                await LoadImageAsync();
            }
            else
            {
                await LoadTextAsync();
            }
        }
        catch (IOException e)
        {
            _loadFailed = true;
            Message = e.Message;
        }
        finally
        {
            IsLoading = false;
            NotifyViewProperties();
        }
    }

    private async Task LoadImageAsync()
    {
        var raw = await _workspace.ReadFileBytesAsync(Project, Path, MaxImageBytes);
        if (_disposed) return;

        if (raw.Kind == RemoteFileBytesKind.TooLarge)
        {
            Message = string.Format(MobileLangResources.Get(MobileLangResourceKind.FileTooLarge), CodeLines.Size(raw.Size), CodeLines.Size(MaxImageBytes));
            return;
        }

        var format = MobileFileLinks.SniffImageFormat(raw.Data);
        var decoded = await Task.Run(() => TryDecodeBitmap(raw.Data));
        if (_disposed)
        {
            decoded?.Bitmap.Dispose();
            return;
        }
        if (decoded is null)
        {
            Message = MobileLangResources.Get(MobileLangResourceKind.FileImageInvalid);
            return;
        }

        ReplaceBitmap(decoded.Value.Bitmap);
        ImageWidth = decoded.Value.Width;
        ImageHeight = decoded.Value.Height;
        ImageFormatName = format ?? System.IO.Path.GetExtension(Path).TrimStart('.').ToUpperInvariant();
        FileSizeBytes = raw.Size;
        IsImage = true;
        ReplaceViewport(new MobileImageViewport(ImageWidth, ImageHeight));
        ZoomScale = ImageViewport!.Scale;
        NotifyViewProperties();
    }

    private async Task LoadTextAsync()
    {
        var content = await _workspace.ReadTextFileAsync(Project, Path, MaxBytes);
        if (_disposed) return;

        switch (content.Kind)
        {
            case RemoteFileContentKind.Binary:
                Message = MobileLangResources.Get(MobileLangResourceKind.FileBinary);
                break;
            case RemoteFileContentKind.TooLarge:
                Message = string.Format(MobileLangResources.Get(MobileLangResourceKind.FileTooLarge), CodeLines.Size(content.Size), CodeLines.Size(MaxBytes));
                break;
            default:
                ApplyLoadedText(content.Text, openInEditMode: _openInEditMode);
                break;
        }
    }

    private void ApplyLoadedText(string text, bool openInEditMode)
    {
        _savedText = text;
        _hasLoadedText = true;
        EditorText = text;
        var (lines, total) = CodeLines.Split(text);
        LineCount = total;
        Lines = lines;
        CappedText = total > lines.Count
            ? string.Format(MobileLangResources.Get(MobileLangResourceKind.LinesCapped), lines.Count, total)
            : null;
        IsMarkdownFile = MobileFileLinks.IsMarkdownExtension(Path);
        if (IsMarkdownFile)
        {
            MarkdownText = text;
            IsMarkdownPreview = !openInEditMode;
        }
        if (openInEditMode)
        {
            IsEditing = true;
            IsMarkdownPreview = false;
            IsWrapped = true;
        }
        NotifyViewProperties();
    }

    private static (Bitmap Bitmap, int Width, int Height)? TryDecodeBitmap(byte[] bytes)
    {
        if (bytes.Length == 0) return null;
        try
        {
            if (Octopus.App.Files.Images.ImageProbe.TryRead(bytes) is { Width: > 0, Height: > 0 } info)
            {
                using var stream = new MemoryStream(bytes, writable: false);
                var longestProbed = Math.Max(info.Width, info.Height);
                var decoded = longestProbed <= MaxDecodedImageSide
                    ? new Bitmap(stream)
                    : info.Width >= info.Height
                        ? Bitmap.DecodeToWidth(stream, MaxDecodedImageSide, BitmapInterpolationMode.HighQuality)
                        : Bitmap.DecodeToHeight(stream, MaxDecodedImageSide, BitmapInterpolationMode.HighQuality);
                return (decoded, info.Width, info.Height);
            }

            using var probe = new MemoryStream(bytes, writable: false);
            var full = new Bitmap(probe);
            var w = full.PixelSize.Width;
            var h = full.PixelSize.Height;
            if (w <= 0 || h <= 0)
            {
                full.Dispose();
                return null;
            }
            var longest = Math.Max(w, h);
            if (longest <= MaxDecodedImageSide)
            {
                return (full, w, h);
            }
            full.Dispose();
            using var scaledStream = new MemoryStream(bytes, writable: false);
            var scaled = w >= h
                ? Bitmap.DecodeToWidth(scaledStream, MaxDecodedImageSide, BitmapInterpolationMode.HighQuality)
                : Bitmap.DecodeToHeight(scaledStream, MaxDecodedImageSide, BitmapInterpolationMode.HighQuality);
            return (scaled, w, h);
        }
        catch
        {
            return null;
        }
    }

    [RelayCommand]
    private void Back()
    {
        if (IsDirty)
        {
            _pendingExitAfterDiscard = true;
            OnPropertyChanged(nameof(DiscardConfirmBody));
            IsDiscardConfirmOpen = true;
            return;
        }
        _navigator.Back();
    }

    [RelayCommand]
    private void EnterEditMode()
    {
        if (!CanEdit) return;
        EditorText = _savedText;
        IsMarkdownPreview = false;
        IsEditing = true;
        NotifyViewProperties();
    }

    [RelayCommand]
    private void CancelEdit()
    {
        if (!IsEditing) return;
        if (IsDirty)
        {
            _pendingExitAfterDiscard = false;
            OnPropertyChanged(nameof(DiscardConfirmBody));
            IsDiscardConfirmOpen = true;
            return;
        }
        ExitEditModeCore();
    }

    [RelayCommand]
    private void ConfirmDiscard()
    {
        IsDiscardConfirmOpen = false;
        var exitPage = _pendingExitAfterDiscard;
        _pendingExitAfterDiscard = false;
        ExitEditModeCore();
        if (exitPage) _navigator.Back();
    }

    private void ExitEditModeCore()
    {
        EditorText = _savedText;
        IsEditing = false;
        if (IsMarkdownFile)
        {
            MarkdownText = _savedText;
        }
        NotifyViewProperties();
    }

    [RelayCommand]
    private void RevertEdits()
    {
        if (!IsEditing) return;
        EditorText = _savedText;
        if (IsMarkdownFile) MarkdownText = _savedText;
        NotifyViewProperties();
    }

    [RelayCommand]
    private async Task SaveAsync()
    {
        if (!CanSave || _disposed) return;
        var textToSave = EditorText ?? "";
        IsSaving = true;
        NotifyViewProperties();
        try
        {
            await _workspace.WriteTextFileAsync(Project, Path, textToSave);
            if (_disposed) return;
            _savedText = textToSave;
            var (lines, total) = CodeLines.Split(textToSave);
            LineCount = total;
            Lines = lines;
            CappedText = total > lines.Count
                ? string.Format(MobileLangResources.Get(MobileLangResourceKind.LinesCapped), lines.Count, total)
                : null;
            if (IsMarkdownFile)
            {
                MarkdownText = textToSave;
            }
            ToastRequested?.Invoke(MobileLangResources.Format(MobileLangResourceKind.FileSavedToast, Title));
        }
        catch (IOException e)
        {
            if (!_disposed) ToastRequested?.Invoke(e.Message);
        }
        finally
        {
            IsSaving = false;
            NotifyViewProperties();
        }
    }

    [RelayCommand]
    private void InsertSnippet(string? snippet)
    {
        if (!IsEditing || string.IsNullOrEmpty(snippet)) return;
        InsertSnippetRequested?.Invoke(snippet);
    }

    [RelayCommand]
    private void OpenFileMenu() => IsFileMenuOpen = true;

    [RelayCommand]
    private void CopyContent()
    {
        IsFileMenuOpen = false;
        if (!CanCopyContent) return;
        CopyTextRequested?.Invoke(IsEditing ? EditorText : _savedText);
        ToastRequested?.Invoke(MobileLangResources.Get(MobileLangResourceKind.FilesContentCopiedToast));
    }

    [RelayCommand]
    private void CopyPath()
    {
        IsFileMenuOpen = false;
        CopyTextRequested?.Invoke(Path);
        ToastRequested?.Invoke(MobileLangResources.Get(MobileLangResourceKind.FilesPathCopiedToast));
    }

    [RelayCommand]
    private void OpenRenameSheet()
    {
        IsFileMenuOpen = false;
        RenameNewName = Title;
        RenameError = null;
        IsRenameSheetOpen = true;
    }

    [RelayCommand]
    private async Task ConfirmRenameAsync()
    {
        if (IsMutating || _disposed) return;
        var nextName = RenameNewName.Trim();
        if (!FilesViewModel.IsValidEntryName(nextName))
        {
            RenameError = MobileLangResources.Get(MobileLangResourceKind.FilesInvalidName);
            return;
        }
        if (string.Equals(nextName, Title, StringComparison.Ordinal))
        {
            IsRenameSheetOpen = false;
            return;
        }

        var parentDir = MobileFileLinks.ParentDirectoryOf(Path) ?? Project.Path;
        var nextPath = FilesViewModel.CombineHostPath(parentDir, nextName);
        RenameError = null;
        IsMutating = true;
        try
        {
            await _workspace.RenameFileAsync(Project, Path, nextPath);
            if (_disposed) return;
            Path = nextPath;
            Title = nextName;
            IsMarkdownFile = MobileFileLinks.IsMarkdownExtension(nextPath);
            if (IsMarkdownFile && _hasLoadedText)
            {
                MarkdownText = IsEditing ? EditorText : _savedText;
            }
            IsRenameSheetOpen = false;
            NotifyViewProperties();
            ToastRequested?.Invoke(MobileLangResources.Format(MobileLangResourceKind.FilesRenamedToast, nextName));
        }
        catch (IOException e)
        {
            RenameError = e.Message;
        }
        finally
        {
            IsMutating = false;
        }
    }

    [RelayCommand]
    private void RequestDeleteFile()
    {
        IsFileMenuOpen = false;
        OnPropertyChanged(nameof(DeleteConfirmTitle));
        IsDeleteConfirmOpen = true;
    }

    [RelayCommand]
    private async Task ConfirmDeleteFileAsync()
    {
        IsDeleteConfirmOpen = false;
        if (IsMutating || _disposed) return;
        IsMutating = true;
        try
        {
            await _workspace.DeleteFileAsync(Project, Path, isDirectory: false);
            if (_disposed) return;
            _navigator.Back();
        }
        catch (IOException e)
        {
            if (!_disposed) ToastRequested?.Invoke(e.Message);
        }
        finally
        {
            IsMutating = false;
        }
    }

    [RelayCommand]
    private void ToggleWrap() => IsWrapped = !IsWrapped;

    [RelayCommand]
    private void TogglePreview()
    {
        if (!IsMarkdownFile) return;
        if (!IsMarkdownPreview && IsEditing)
        {
            MarkdownText = EditorText;
        }
        IsMarkdownPreview = !IsMarkdownPreview;
    }

    [RelayCommand]
    private void ZoomIn()
    {
        if (!IsImage || ImageViewport is not { } viewport || !viewport.CanZoomIn) return;
        viewport.ZoomIn();
    }

    [RelayCommand]
    private void ZoomOut()
    {
        if (!IsImage || ImageViewport is not { } viewport || !viewport.CanZoomOut) return;
        viewport.ZoomOut();
    }

    [RelayCommand]
    private void ResetZoom()
    {
        if (!IsImage || ImageViewport is not { } viewport) return;
        viewport.ToggleFitZoom();
    }

    [RelayCommand]
    private async Task DownloadAsync()
    {
        IsFileMenuOpen = false;
        if (!CanDownload || _disposed) return;
        using var cts = new CancellationTokenSource();
        _downloadCts = cts;
        IsDownloading = true;
        DownloadProgress = 0;
        DownloadingLabel = string.Format(MobileLangResources.Get(MobileLangResourceKind.FileDownloading), Title);
        OnPropertyChanged(nameof(CanDownload));
        try
        {
            var progress = new DirectProgress<double>(fraction =>
            {
                void Apply()
                {
                    if (!IsDownloading) return;
                    DownloadProgress = fraction;
                    var percent = (int)Math.Round(Math.Clamp(fraction, 0, 1) * 100);
                    DownloadingLabel = percent > 0
                        ? string.Format(MobileLangResources.Get(MobileLangResourceKind.FileDownloadingPercent), Title, percent)
                        : string.Format(MobileLangResources.Get(MobileLangResourceKind.FileDownloading), Title);
                }
                if (Dispatcher.UIThread.CheckAccess()) Apply();
                else Dispatcher.UIThread.Post(Apply);
            });

            var notice = await FileDownloading.DownloadAndSaveAsync(
                _workspace,
                Project,
                Path,
                TopLevelProvider?.Invoke(),
                progress,
                cts.Token);
            if (!string.IsNullOrEmpty(notice) && !_disposed)
            {
                ToastRequested?.Invoke(notice);
            }
        }
        finally
        {
            Interlocked.CompareExchange(ref _downloadCts, null, cts);
            IsDownloading = false;
            DownloadingLabel = null;
            DownloadProgress = 0;
            OnPropertyChanged(nameof(CanDownload));
        }
    }

    [RelayCommand]
    private void CancelDownload()
    {
        var cts = Interlocked.Exchange(ref _downloadCts, null);
        if (cts is null) return;
        try { cts.Cancel(); }
        catch (ObjectDisposedException) { }
    }

    [RelayCommand]
    private void OpenLink(string? target)
    {
        if (string.IsNullOrWhiteSpace(target)) return;
        if (MobileFileLinks.IsWebUrl(target) && Uri.TryCreate(target.Trim(), UriKind.Absolute, out var uri))
        {
            _openBrowser(uri);
            return;
        }
        var baseDir = MobileFileLinks.ParentDirectoryOf(Path) ?? Project.Path;
        if (MobileFileLinks.ResolveRemotePath(target, baseDir) is { } resolved)
        {
            _navigator.ShowFile(Project, resolved);
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        CancelDownload();
        ReplaceViewport(null);
        ReplaceBitmap(null);
    }

    private void ReplaceViewport(MobileImageViewport? next)
    {
        ImageViewport?.Changed -= OnViewportChanged;
        ImageViewport = next;
        ImageViewport?.Changed += OnViewportChanged;
    }

    private void OnViewportChanged()
    {
        if (ImageViewport is not { } viewport) return;
        ZoomScale = viewport.Scale;
        NotifyZoomProperties();
    }

    private void ReplaceBitmap(Bitmap? next)
    {
        var prev = ImageBitmap;
        ImageBitmap = next;
        prev?.Dispose();
    }

    private void NotifyViewProperties()
    {
        OnPropertyChanged(nameof(MetaText));
        OnPropertyChanged(nameof(HasMetaText));
        OnPropertyChanged(nameof(Subtitle));
        OnPropertyChanged(nameof(ShowImage));
        OnPropertyChanged(nameof(ShowMarkdownPreview));
        OnPropertyChanged(nameof(ShowCodeLines));
        OnPropertyChanged(nameof(ShowEditor));
        OnPropertyChanged(nameof(CanEdit));
        OnPropertyChanged(nameof(ShowEditButton));
        OnPropertyChanged(nameof(IsDirty));
        OnPropertyChanged(nameof(CanSave));
        OnPropertyChanged(nameof(EditorStatsText));
        OnPropertyChanged(nameof(ShowWrapButton));
        OnPropertyChanged(nameof(ShowPreviewToggle));
        OnPropertyChanged(nameof(ShowViewToolbar));
        OnPropertyChanged(nameof(ShowEditToolbar));
        OnPropertyChanged(nameof(CanDownload));
        OnPropertyChanged(nameof(CanCopyContent));
        OnPropertyChanged(nameof(CanManageFile));
        OnPropertyChanged(nameof(ShowMessageDownloadButton));
        OnPropertyChanged(nameof(ShowRetryButton));
        OnPropertyChanged(nameof(IsCapped));
        NotifyZoomProperties();
    }

    private void NotifyZoomProperties()
    {
        OnPropertyChanged(nameof(IsZoomFit));
        OnPropertyChanged(nameof(CanZoomIn));
        OnPropertyChanged(nameof(CanZoomOut));
        OnPropertyChanged(nameof(ZoomLabel));
    }

    partial void OnMessageChanged(string? value)
    {
        OnPropertyChanged(nameof(HasMessage));
        NotifyViewProperties();
    }

    partial void OnCappedTextChanged(string? value) => OnPropertyChanged(nameof(IsCapped));

    partial void OnLineCountChanged(int value)
    {
        OnPropertyChanged(nameof(MetaText));
        OnPropertyChanged(nameof(HasMetaText));
        OnPropertyChanged(nameof(Subtitle));
        OnPropertyChanged(nameof(NumberWidth));
    }

    partial void OnIsWrappedChanged(bool value)
    {
        OnPropertyChanged(nameof(Wrapping));
        OnPropertyChanged(nameof(HorizontalScroll));
    }

    partial void OnIsMarkdownPreviewChanged(bool value) => NotifyViewProperties();

    partial void OnEditorTextChanged(string value)
    {
        if (IsEditing)
        {
            OnPropertyChanged(nameof(IsDirty));
            OnPropertyChanged(nameof(CanSave));
            OnPropertyChanged(nameof(EditorStatsText));
            OnPropertyChanged(nameof(MetaText));
            OnPropertyChanged(nameof(Subtitle));
            if (IsMarkdownFile && IsMarkdownPreview)
            {
                MarkdownText = value;
            }
        }
    }

    partial void OnRenameErrorChanged(string? value) => OnPropertyChanged(nameof(HasRenameError));
}

/// <summary>What the file viewer and the diff page share: lines cut to size, numbers, sizes in words.</summary>
internal static class CodeLines
{
    /// <summary>The lines of a text (at most <see cref="FileViewerViewModel.MaxLines"/>) and how many it has in all. A last empty line after the final newline is not one.</summary>
    public static (IReadOnlyList<FileLine> Lines, int Total) Split(string text)
    {
        var lines = new List<FileLine>();
        var total = 0;
        var start = 0;
        while (start < text.Length)
        {
            var end = text.IndexOf('\n', start);
            if (end < 0) end = text.Length;
            total++;
            if (lines.Count < FileViewerViewModel.MaxLines)
            {
                lines.Add(new FileLine(total.ToString(CultureInfo.InvariantCulture), Shown(text.AsSpan(start, end - start))));
            }
            start = end + 1;
        }
        return (lines, total);
    }

    /// <summary>A line as shown: without its carriage return, tabs as four spaces, cut when very long.</summary>
    public static string Shown(ReadOnlySpan<char> line)
    {
        if (line.Length > 0 && line[^1] == '\r') line = line[..^1];
        var cut = line.Length > FileViewerViewModel.MaxLineLength;
        var text = (cut ? line[..FileViewerViewModel.MaxLineLength] : line).ToString().Replace("\t", "    ", StringComparison.Ordinal);
        return cut ? text + "…" : text;
    }

    /// <summary>The number column of the monospace face at the pages' size: room for the digits of <paramref name="last"/>.</summary>
    public static double NumberWidth(int last) => Math.Max(2, last.ToString(CultureInfo.InvariantCulture).Length) * 7.5 + 4;

    /// <summary>"18 KB", "1.2 MB".</summary>
    public static string Size(long bytes) => bytes switch
    {
        < 1024 => bytes.ToString(CultureInfo.InvariantCulture) + " B",
        < 1024 * 1024 => (bytes / 1024.0).ToString("0.#", CultureInfo.InvariantCulture) + " KB",
        < 1024L * 1024 * 1024 => (bytes / (1024.0 * 1024)).ToString("0.#", CultureInfo.InvariantCulture) + " MB",
        _ => (bytes / (1024.0 * 1024 * 1024)).ToString("0.#", CultureInfo.InvariantCulture) + " GB",
    };
}
