using System.Collections.ObjectModel;
using System.Security.Cryptography;
using System.Text;
using AwA.Arc;
using AwA.Arc.Editor.Lsp;
using AwAUI.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using Octopus.App.Files.Documents;
using Octopus.App.Localization;
using Octopus.Core.Settings;

namespace Octopus.App.Files;

/// <summary>Request payload sent to <see cref="AwFileTabState.InlineAiHandler"/> when submitting an inline AI prompt.</summary>
public sealed record AwInlineAiRequest(
    string Mode,
    string Prompt,
    string FilePath,
    string LanguageId,
    string FullText,
    string? SelectedText = null,
    int CursorLine = 1,
    Action<string>? OnStreamChunk = null);

/// <summary>Result returned from <see cref="AwFileTabState.InlineAiHandler"/> for Edit or Ask mode.</summary>
public sealed record AwInlineAiResult(
    bool Succeeded,
    string? ResponseText = null,
    string? ProposedContent = null,
    string? ErrorMessage = null);

/// <summary>Cursor context sent to <see cref="AwFileTabState.InlineCompletionHandler"/> for Tab ghost-text completion.</summary>
public sealed record AwInlineCompletionRequest(
    string FilePath,
    string LanguageId,
    string Prefix,
    string Suffix,
    int CursorLine,
    int CursorColumn,
    int CandidateIndex = 0,
    IReadOnlyList<string>? PreviousCandidates = null);

/// <summary>One message turn in <see cref="AwFileTabState.EditorChatTurns"/>.</summary>
public sealed record AwEditorChatTurn(string Role, string Content, bool IsStreaming = false);

/// <summary>Request payload sent to <see cref="AwFileTabState.EditorChatHandler"/> for current-file AI chat.</summary>
public sealed record AwEditorChatRequest(
    IReadOnlyList<AwEditorChatTurn> History,
    string UserMessage,
    string FilePath,
    string LanguageId,
    string DocumentText,
    string SelectedText,
    int CursorLine,
    bool IncludeFileContext,
    Action<string>? OnStreamChunk = null);

/// <summary>
/// Stateful view-model backing <see cref="AwFileTabView"/> across code, Markdown, image/SVG, and audio/video
/// files, including local debounced file watching, atomic BOM/CRLF-preserving save, encoding conversion,
/// remote/SSH refresh with unsaved-changes conflict protection (#390), and LSP attachment.
/// </summary>
public sealed partial class AwFileTabState : ObservableObject, IDisposable
{
    public static readonly TimeSpan LocalWatchDebounceDelay = TimeSpan.FromMilliseconds(250);

    private const long MaxWatchReadBytes = 10L * 1024 * 1024;
    private const long SelfSaveSuppressionWindowMs = 750;
    private const int MaxGhostCompletionCandidates = 3;
    private const int GhostCompletionMaxPrefixChars = 4000;
    private const int GhostCompletionMaxSuffixChars = 2000;

    private readonly Lock _watchGate = new();
    private readonly List<string> _ghostCandidates = [];
    private IDisposable? _lspBinding;
    private FileSystemWatcher? _localWatcher;
    private Timer? _localWatchDebounceTimer;
    private string? _watchedFileName;
    private SynchronizationContext? _watchSyncContext;
    private long _suppressLocalWatchUntilTick;
    private int _localReloadInFlight;
    private byte[]? _lastDiskHash;
    private long _lastDiskLength = -1;
    private byte[]? _pendingDiskHash;
    private long _pendingDiskLength = -1;
    private bool _pendingDiskHasBom;
    private string _pendingDiskNewLine = "\n";
    private bool _pendingDiskIsUtf8 = true;
    private string _pendingDiskEncodingName = "UTF-8";
    private byte[]? _pendingDiskRawBytes;
    private bool _hasBom;
    private string _newLine = "\n";
    private byte[]? _rawNonUtf8Bytes;
    private bool _convertedToUtf8PendingSave;
    private CancellationTokenSource? _inlineAiCts;
    private CancellationTokenSource? _ghostCompletionCts;
    private CancellationTokenSource? _editorChatCts;
    private int _ghostCompletionRequestId;
    private int _ghostCandidateIndex;
    private int _ghostAnchorOffset;
    private int _ghostAnchorLine = 1;
    private int _ghostAnchorColumn = 1;
    private IReadOnlyList<AwMarkdownChecklistItem> _markdownChecklistItems = [];
    private AwMarkdownFrontmatter? _markdownFrontmatter;
    private bool _disposed;

    public AwFileTabState(AwFileLocation location, AwFileKind? kind = null, string? languageId = null)
    {
        ArgumentNullException.ThrowIfNull(location);
        Location = location;
        Kind = kind ?? AwFileKinds.Detect(location.DisplayPath);
        LanguageId = string.IsNullOrWhiteSpace(languageId) ? AwFileKinds.LanguageIdFor(location.DisplayPath) : languageId;
    }

    public AwFileLocation Location { get; private set; }

    public AwFileKind Kind { get; }

    public string LanguageId { get; }

    public bool IsRemoteFile => Location.IsRemote;

    public bool ShowHtmlPreviewButton => Kind == AwFileKind.Code && AwFileKinds.IsHtmlFile(Location.DisplayPath);

    public bool IsCodeEditorActive =>
        Kind == AwFileKind.Code
        || (Kind == AwFileKind.Markdown && ShowMarkdownSource)
        || (Kind == AwFileKind.Svg && ShowSvgSource);

    public bool HasBom => _hasBom;

    public string LineEnding => _newLine;

    public bool IsWatchingLocalFile
    {
        get
        {
            lock (_watchGate)
            {
                return _localWatcher is not null;
            }
        }
    }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasUnsavedChanges), nameof(CanSave))]
    public partial string Text { get; set; } = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasUnsavedChanges), nameof(CanSave))]
    public partial string SavedText { get; private set; } = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasUnsavedChanges), nameof(CanSave), nameof(IsGhostCompletionAllowed))]
    public partial bool IsReadOnly { get; set; }

    [ObservableProperty]
    public partial string? ReadOnlyReason { get; set; }

    [ObservableProperty]
    public partial bool CanConvertToUtf8 { get; set; }

    [ObservableProperty]
    public partial bool HasEncodingWarning { get; set; }

    [ObservableProperty]
    public partial string DetectedEncodingName { get; set; } = "UTF-8";

    [ObservableProperty]
    public partial int LineCount { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(FormattedFileSize))]
    public partial long FileSizeBytes { get; private set; }

    [ObservableProperty]
    public partial bool IsRefreshing { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasRemoteConflict), nameof(HasAnyConflict))]
    public partial string? PendingRemoteContent { get; private set; }

    [ObservableProperty]
    public partial string? RemoteConflictMessage { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasAnyConflict))]
    public partial bool HasDiskChanged { get; set; }

    [ObservableProperty]
    public partial string? PendingDiskContent { get; private set; }

    [ObservableProperty]
    public partial string? DiskConflictMessage { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSaveError))]
    public partial string? SaveError { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasNotice))]
    public partial string? Notice { get; set; }

    [ObservableProperty]
    public partial bool WordWrap { get; set; }

    [ObservableProperty]
    public partial bool ShowMinimap { get; set; }

    [ObservableProperty]
    public partial double FontSize { get; set; } = 13.5;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CursorStatusText))]
    public partial int CursorLine { get; set; } = 1;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CursorStatusText))]
    public partial int CursorColumn { get; set; } = 1;

    [ObservableProperty]
    public partial bool IsGoToLineOpen { get; set; }

    [ObservableProperty]
    public partial string GoToLineInput { get; set; } = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsGhostCompletionAllowed))]
    public partial bool IsInlineAiOpen { get; set; }

    [ObservableProperty]
    public partial string InlineAiMode { get; set; } = "edit";

    [ObservableProperty]
    public partial string InlineAiPrompt { get; set; } = string.Empty;

    [ObservableProperty]
    public partial bool IsInlineAiBusy { get; set; }

    [ObservableProperty]
    public partial string? InlineAiResponse { get; set; }

    [ObservableProperty]
    public partial string? InlineAiProposedContent { get; set; }

    [ObservableProperty]
    public partial string? InlineAiError { get; set; }

    [ObservableProperty]
    public partial string? InlineAiSelectionText { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasGhostCompletion), nameof(GhostCompletionHintText))]
    public partial string? GhostCompletionText { get; set; }

    [ObservableProperty]
    public partial bool IsGhostCompletionLoading { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsGhostCompletionAllowed))]
    public partial bool AutoCompleteEnabled { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsGhostCompletionAllowed))]
    public partial bool AutoCompleteAllowRemote { get; set; }

    [ObservableProperty]
    public partial int AutoCompleteDebounceMs { get; set; } = InlineAiSettings.DefaultAutoCompleteDebounceMs;

    [ObservableProperty]
    public partial bool IsEditorChatOpen { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanSubmitEditorChat))]
    public partial string EditorChatInput { get; set; } = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanSubmitEditorChat))]
    public partial bool IsEditorChatStreaming { get; set; }

    [ObservableProperty]
    public partial bool EditorChatIncludeFileContext { get; set; } = true;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasEditorChatError))]
    public partial string? EditorChatError { get; set; }

    [ObservableProperty]
    public partial string? EditorChatSelectionText { get; set; }

    public ObservableCollection<AwEditorChatTurn> EditorChatTurns { get; } = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsCodeEditorActive), nameof(IsGhostCompletionAllowed))]
    public partial bool ShowMarkdownSource { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsCodeEditorActive), nameof(IsGhostCompletionAllowed))]
    public partial bool ShowSvgSource { get; set; }

    [ObservableProperty]
    public partial double MediaZoom { get; set; } = 1.0;

    [ObservableProperty]
    public partial bool IsImageFit { get; set; } = true;

    [ObservableProperty]
    public partial int ImagePixelWidth { get; set; }

    [ObservableProperty]
    public partial int ImagePixelHeight { get; set; }

    [ObservableProperty]
    public partial string? ImageFormatName { get; set; }

    [ObservableProperty]
    public partial byte[]? ImageBytes { get; set; }

    [ObservableProperty]
    public partial MediaSource? MediaSource { get; set; }

    [ObservableProperty]
    public partial MediaController? MediaController { get; set; }

    [ObservableProperty]
    public partial MediaBackend? MediaBackend { get; set; }

    [ObservableProperty]
    public partial int VideoPixelWidth { get; set; } = 16;

    [ObservableProperty]
    public partial int VideoPixelHeight { get; set; } = 9;

    [ObservableProperty]
    public partial bool VideoLoop { get; set; }

    [ObservableProperty]
    public partial TimeSpan? VideoDuration { get; set; }

    [ObservableProperty]
    public partial IReadOnlyList<CodeEditorGitLineChange> GitLineChanges { get; set; } = [];

    [ObservableProperty]
    public partial LanguageClient? LanguageClient { get; set; }

    [ObservableProperty]
    public partial Uri? LspDocumentUri { get; set; }

    [ObservableProperty]
    public partial bool IsLspAttached { get; private set; }

    public bool HasUnsavedChanges =>
        !IsReadOnly && (_convertedToUtf8PendingSave || !string.Equals(Text, SavedText, StringComparison.Ordinal));

    public bool CanSave => !IsReadOnly && HasUnsavedChanges;

    public bool HasRemoteConflict => PendingRemoteContent is not null;

    public bool HasAnyConflict => HasRemoteConflict || HasDiskChanged;

    public bool HasSaveError => !string.IsNullOrWhiteSpace(SaveError);

    public bool HasNotice => !string.IsNullOrWhiteSpace(Notice);

    public string CursorStatusText => $"Ln {CursorLine}, Col {CursorColumn}";

    public string FormattedFileSize => AwCodeFileText.FormatByteSize(FileSizeBytes);

    public bool HasGhostCompletion => !string.IsNullOrEmpty(GhostCompletionText);

    public bool IsGhostCompletionAllowed =>
        IsCodeEditorActive
        && !IsReadOnly
        && !IsInlineAiOpen
        && AutoCompleteEnabled
        && (!IsRemoteFile || AutoCompleteAllowRemote);

    public int GhostCompletionCandidateCount => _ghostCandidates.Count;

    public int GhostCompletionCandidateIndex => _ghostCandidateIndex;

    public int GhostCompletionAnchorLine => _ghostAnchorLine;

    public int GhostCompletionAnchorColumn => _ghostAnchorColumn;

    public string GhostCompletionHintText
    {
        get
        {
            if (!HasGhostCompletion)
            {
                return string.Empty;
            }

            var baseHint = AppLangResources.Get(AppLangResourceKind.InlineCompletionHintBadge);
            return _ghostCandidates.Count > 1
                ? $"{baseHint} · {_ghostCandidateIndex + 1}/{_ghostCandidates.Count}"
                : baseHint;
        }
    }

    public bool HasEditorChatTurns => EditorChatTurns.Count > 0;

    public bool HasEditorChatError => !string.IsNullOrWhiteSpace(EditorChatError);

    public bool CanSubmitEditorChat => !IsEditorChatStreaming && !string.IsNullOrWhiteSpace(EditorChatInput);

    public IReadOnlyList<AwMarkdownChecklistItem> MarkdownChecklistItems => _markdownChecklistItems;

    public bool HasMarkdownChecklists => Kind == AwFileKind.Markdown && _markdownChecklistItems.Count > 0;

    public int CompletedChecklistCount { get; private set; }

    public AwMarkdownFrontmatter? MarkdownFrontmatter => _markdownFrontmatter;

    /// <summary>Optional async writer used by <see cref="SaveAsync"/> (falls back to atomic local file write).</summary>
    public Func<string, CancellationToken, Task>? SaveHandler { get; set; }

    /// <summary>Optional async remote fetcher used by <see cref="RefreshRemoteAsync"/> (#390).</summary>
    public Func<CancellationToken, Task<string>>? RemoteRefreshHandler { get; set; }

    /// <summary>Optional async inline AI handler invoked when submitting a Cmd+K Edit/Ask prompt.</summary>
    public Func<AwInlineAiRequest, CancellationToken, Task<AwInlineAiResult>>? InlineAiHandler { get; set; }

    /// <summary>Optional async inline completion handler invoked for debounced Tab ghost-text suggestions.</summary>
    public Func<AwInlineCompletionRequest, CancellationToken, Task<string?>>? InlineCompletionHandler { get; set; }

    /// <summary>Optional async handler invoked when submitting a current-file AI chat turn.</summary>
    public Func<AwEditorChatRequest, CancellationToken, Task<string>>? EditorChatHandler { get; set; }

    /// <summary>Optional UI-thread marshal action used by the local <see cref="FileSystemWatcher"/>.</summary>
    public Action<Action>? UiThreadDispatcher { get; set; }

    /// <summary>Raised when a Go-To-Line navigation is requested.</summary>
    public event Action<int, int?>? LineNavigationRequested;

    /// <summary>Raised when an external caller requests opening the editor Find widget.</summary>
    public event Action? FindRequested;

    /// <summary>Raised when an external caller requests opening the editor Find &amp; Replace widget.</summary>
    public event Action? ReplaceRequested;

    /// <summary>Raised when Fit or 1:1 resets the image/SVG pan offset.</summary>
    public event Action? MediaViewportResetRequested;

    /// <summary>Raised after a clean local file is automatically reloaded from disk.</summary>
    public event Action? DiskContentReloaded;

    /// <summary>Loads initial clean content (sets both <see cref="Text"/> and <see cref="SavedText"/>).</summary>
    public void LoadCleanText(string content)
    {
        var normalized = content ?? string.Empty;
        var parsed = AwCodeFileText.FromRawText(normalized);
        _hasBom = false;
        _newLine = parsed.NewLine;
        _rawNonUtf8Bytes = null;
        _convertedToUtf8PendingSave = false;
        HasEncodingWarning = false;
        CanConvertToUtf8 = false;
        DetectedEncodingName = "UTF-8";

        SavedText = normalized;
        Text = normalized;
        LineCount = AwCodeFileText.CountLines(normalized);
        FileSizeBytes = Encoding.UTF8.GetByteCount(normalized);
        PendingRemoteContent = null;
        RemoteConflictMessage = null;
        ClearPendingDiskConflict();
        DismissGhostCompletion();
        SaveError = null;
        Notice = null;

        ProbeLocalDiskMetadataIfPresent();
    }

    /// <summary>
    /// Decodes raw bytes with strict UTF-8 detection, recording BOM, line ending style, byte size,
    /// and non-UTF-8 encoding warning state when bytes are not valid UTF-8.
    /// </summary>
    public void LoadRawBytes(byte[] bytes)
    {
        ArgumentNullException.ThrowIfNull(bytes);

        _lastDiskHash = SHA256.HashData(bytes);
        _lastDiskLength = bytes.Length;
        FileSizeBytes = bytes.Length;
        _convertedToUtf8PendingSave = false;
        PendingRemoteContent = null;
        RemoteConflictMessage = null;
        ClearPendingDiskConflict();
        DismissGhostCompletion();
        SaveError = null;
        Notice = null;

        if (Kind == AwFileKind.Image)
        {
            ImageBytes = bytes;
            return;
        }

        if (AwCodeFileText.TryDecode(bytes, out var doc, out var encodingName))
        {
            _hasBom = doc.HasBom;
            _newLine = doc.NewLine;
            _rawNonUtf8Bytes = null;
            DetectedEncodingName = encodingName;
            HasEncodingWarning = false;
            CanConvertToUtf8 = false;
            SavedText = doc.Text;
            Text = doc.Text;
            LineCount = AwCodeFileText.CountLines(doc.Text);
        }
        else
        {
            var decoded = AwCodeFileText.DecodeNonUtf8BestEffort(bytes, string.Empty);
            _hasBom = false;
            _newLine = "\n";
            _rawNonUtf8Bytes = bytes;
            DetectedEncodingName = encodingName;
            HasEncodingWarning = true;
            CanConvertToUtf8 = true;
            IsReadOnly = true;
            ReadOnlyReason = AppLangResources.Get(AppLangResourceKind.MdReadOnlyNotUtf8);
            SavedText = decoded;
            Text = decoded;
            LineCount = AwCodeFileText.CountLines(decoded);
        }

        OnPropertyChanged(nameof(HasUnsavedChanges));
        OnPropertyChanged(nameof(CanSave));
    }

    /// <summary>
    /// Converts a non-UTF-8 buffer in memory to UTF-8 and enables editing (persisted to disk when saved).
    /// </summary>
    public bool ConvertToUtf8()
    {
        if (_disposed || (!CanConvertToUtf8 && !HasEncodingWarning))
        {
            return false;
        }

        var decoded = AwCodeFileText.DecodeNonUtf8BestEffort(_rawNonUtf8Bytes, Text);
        _hasBom = false;
        _newLine = "\n";
        _rawNonUtf8Bytes = null;
        _convertedToUtf8PendingSave = true;
        DetectedEncodingName = "UTF-8";
        HasEncodingWarning = false;
        CanConvertToUtf8 = false;
        IsReadOnly = false;
        ReadOnlyReason = null;
        Text = decoded;
        LineCount = AwCodeFileText.CountLines(decoded);
        FileSizeBytes = Encoding.UTF8.GetByteCount(decoded);
        OnPropertyChanged(nameof(HasUnsavedChanges));
        OnPropertyChanged(nameof(CanSave));
        return true;
    }

    /// <summary>Applies user editor edits, marking the buffer dirty whenever text diverges from <see cref="SavedText"/>.</summary>
    public void ApplyEditorText(string content)
    {
        if (string.Equals(Text, content, StringComparison.Ordinal))
        {
            return;
        }

        DismissGhostCompletion();
        Text = content;
        SaveError = null;
    }

    /// <summary>
    /// Toggles the Markdown task-list checkbox on the 1-based <paramref name="lineNumber"/> in-place,
    /// preserving original line endings and formatting while marking the document dirty.
    /// </summary>
    public bool ToggleMarkdownChecklistItem(int lineNumber)
    {
        if (_disposed || IsReadOnly || Kind != AwFileKind.Markdown || lineNumber < 1)
        {
            return false;
        }

        var updated = AwMarkdownDocumentHelpers.ToggleChecklistItem(Text, lineNumber);
        if (string.Equals(updated, Text, StringComparison.Ordinal))
        {
            return false;
        }

        ApplyEditorText(updated);
        return true;
    }

    /// <summary>
    /// Starts a lightweight, debounced (~250ms) local <see cref="FileSystemWatcher"/> when
    /// <see cref="Location"/> points to an existing local file. Safe to call multiple times.
    /// </summary>
    public bool StartLocalWatch()
    {
        if (_disposed || IsRemoteFile || string.IsNullOrWhiteSpace(Location.FilePath))
        {
            return false;
        }

        string fullPath;
        try
        {
            fullPath = Path.GetFullPath(Location.FilePath);
        }
        catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }

        if (!File.Exists(fullPath))
        {
            return false;
        }

        var directory = Path.GetDirectoryName(fullPath);
        var fileName = Path.GetFileName(fullPath);
        if (string.IsNullOrWhiteSpace(directory) || string.IsNullOrWhiteSpace(fileName) || !Directory.Exists(directory))
        {
            return false;
        }

        lock (_watchGate)
        {
            if (_disposed)
            {
                return false;
            }

            if (_localWatcher is not null)
            {
                return true;
            }

            _watchedFileName = fileName;
            _watchSyncContext = SynchronizationContext.Current;
            FileSystemWatcher? watcher = null;
            try
            {
                watcher = new FileSystemWatcher(directory)
                {
                    IncludeSubdirectories = false,
                    NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.Size | NotifyFilters.FileName | NotifyFilters.CreationTime,
                };
                watcher.Changed += OnLocalWatcherEvent;
                watcher.Created += OnLocalWatcherEvent;
                watcher.Renamed += OnLocalWatcherRenamed;
                watcher.EnableRaisingEvents = true;

                _localWatchDebounceTimer = new Timer(
                    static state => ((AwFileTabState)state!).OnLocalWatchDebounceElapsed(),
                    this,
                    Timeout.InfiniteTimeSpan,
                    Timeout.InfiniteTimeSpan);
                _localWatcher = watcher;
                return true;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or PlatformNotSupportedException)
            {
                watcher?.Dispose();
                return false;
            }
        }
    }

    /// <summary>Stops and disposes the active local <see cref="FileSystemWatcher"/>, if any.</summary>
    public void StopLocalWatch()
    {
        FileSystemWatcher? watcher;
        Timer? timer;
        lock (_watchGate)
        {
            watcher = _localWatcher;
            _localWatcher = null;
            timer = _localWatchDebounceTimer;
            _localWatchDebounceTimer = null;
            _watchedFileName = null;
        }

        if (watcher is not null)
        {
            watcher.EnableRaisingEvents = false;
            watcher.Changed -= OnLocalWatcherEvent;
            watcher.Created -= OnLocalWatcherEvent;
            watcher.Renamed -= OnLocalWatcherRenamed;
            watcher.Dispose();
        }

        timer?.Dispose();
    }

    public async Task<bool> SaveAsync(CancellationToken ct = default)
    {
        if (_disposed || IsReadOnly)
        {
            return false;
        }

        var encodedBytes = AwCodeFileText.Encode(Text, _hasBom, _newLine);
        Volatile.Write(ref _suppressLocalWatchUntilTick, Environment.TickCount64 + SelfSaveSuppressionWindowMs);

        try
        {
            if (SaveHandler is not null)
            {
                var toSave = AwCodeFileText.ApplyNewLine(Text, _newLine);
                await SaveHandler(toSave, ct);
            }
            else if (!string.IsNullOrWhiteSpace(Location.FilePath))
            {
                await AwAtomicFileWriter.WriteAllBytesAsync(Location.FilePath, encodedBytes, ct);
            }

            Volatile.Write(ref _suppressLocalWatchUntilTick, Environment.TickCount64 + SelfSaveSuppressionWindowMs);
            _lastDiskHash = SHA256.HashData(encodedBytes);
            _lastDiskLength = encodedBytes.Length;
            FileSizeBytes = encodedBytes.Length;
            _convertedToUtf8PendingSave = false;
            SavedText = Text;
            PendingRemoteContent = null;
            RemoteConflictMessage = null;
            ClearPendingDiskConflict();
            SaveError = null;
            OnPropertyChanged(nameof(HasUnsavedChanges));
            OnPropertyChanged(nameof(CanSave));
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            SaveError = e.Message;
            return false;
        }
    }

    /// <summary>
    /// Refreshes remote/SSH file content (#390). When clean, updates the editor immediately; when dirty and the
    /// remote content differs from the local unsaved buffer, opens the conflict banner without discarding edits.
    /// </summary>
    public async Task<bool> RefreshRemoteAsync(CancellationToken ct = default)
    {
        if (_disposed || !IsRemoteFile || IsRefreshing || RemoteRefreshHandler is null)
        {
            return false;
        }

        IsRefreshing = true;
        try
        {
            var latest = await RemoteRefreshHandler(ct);
            if (_disposed)
            {
                return false;
            }

            ApplyIncomingRemoteContent(latest);
            return true;
        }
        catch (Exception e) when (e is IOException or InvalidOperationException)
        {
            SaveError = e.Message;
            return false;
        }
        finally
        {
            IsRefreshing = false;
        }
    }

    /// <summary>Processes newly fetched remote/disk content with unsaved-changes conflict detection (#390).</summary>
    public void ApplyIncomingRemoteContent(string remoteContent)
    {
        if (!HasUnsavedChanges)
        {
            SavedText = remoteContent;
            Text = remoteContent;
            PendingRemoteContent = null;
            RemoteConflictMessage = null;
            return;
        }

        if (string.Equals(remoteContent, Text, StringComparison.Ordinal))
        {
            SavedText = remoteContent;
            PendingRemoteContent = null;
            RemoteConflictMessage = null;
            return;
        }

        PendingRemoteContent = remoteContent;
        RemoteConflictMessage = $"Remote file \"{Location.Label}\" changed while you have unsaved edits.";
    }

    /// <summary>Discards local unsaved edits and loads the latest remote content from the conflict banner.</summary>
    public void ReloadFromRemoteConflict()
    {
        if (PendingRemoteContent is not { } latest)
        {
            return;
        }

        _convertedToUtf8PendingSave = false;
        SavedText = latest;
        Text = latest;
        PendingRemoteContent = null;
        RemoteConflictMessage = null;
        SaveError = null;
        OnPropertyChanged(nameof(HasUnsavedChanges));
        OnPropertyChanged(nameof(CanSave));
    }

    /// <summary>Discards local unsaved edits and reloads the external disk change from the conflict banner.</summary>
    public void ReloadFromDiskConflict()
    {
        if (PendingDiskContent is { } latest)
        {
            _lastDiskHash = _pendingDiskHash;
            _lastDiskLength = _pendingDiskLength;
            _hasBom = _pendingDiskHasBom;
            _newLine = _pendingDiskNewLine;
            _convertedToUtf8PendingSave = false;
            DetectedEncodingName = _pendingDiskEncodingName;
            if (_pendingDiskIsUtf8)
            {
                _rawNonUtf8Bytes = null;
                HasEncodingWarning = false;
                CanConvertToUtf8 = false;
            }
            else
            {
                _rawNonUtf8Bytes = _pendingDiskRawBytes;
                HasEncodingWarning = true;
                CanConvertToUtf8 = true;
                IsReadOnly = true;
                ReadOnlyReason = AppLangResources.Get(AppLangResourceKind.MdReadOnlyNotUtf8);
            }

            if (_pendingDiskLength >= 0)
            {
                FileSizeBytes = _pendingDiskLength;
            }

            SavedText = latest;
            Text = latest;
            LineCount = AwCodeFileText.CountLines(latest);
            ClearPendingDiskConflict();
            SaveError = null;
            OnPropertyChanged(nameof(HasUnsavedChanges));
            OnPropertyChanged(nameof(CanSave));
            DiskContentReloaded?.Invoke();
            return;
        }

        if (!IsRemoteFile && !string.IsNullOrWhiteSpace(Location.FilePath) && File.Exists(Location.FilePath))
        {
            try
            {
                var bytes = File.ReadAllBytes(Location.FilePath);
                LoadRawBytes(bytes);
                DiskContentReloaded?.Invoke();
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                SaveError = e.Message;
            }
        }
    }

    /// <summary>Dismisses the remote or disk conflict banner while preserving local unsaved edits.</summary>
    public void KeepMineOnConflict()
    {
        PendingRemoteContent = null;
        RemoteConflictMessage = null;
        if (_pendingDiskHash is not null)
        {
            _lastDiskHash = _pendingDiskHash;
            _lastDiskLength = _pendingDiskLength;
        }

        ClearPendingDiskConflict();
    }

    public void RequestFind() => FindRequested?.Invoke();

    public void RequestReplace() => ReplaceRequested?.Invoke();

    /// <summary>Opens the inline AI command bar in <c>"edit"</c> or <c>"ask"</c> mode.</summary>
    public void OpenInlineAi(string mode = "edit")
    {
        if (_disposed)
        {
            return;
        }

        DismissGhostCompletion();
        InlineAiMode = NormalizeInlineAiMode(mode);
        InlineAiError = null;
        IsInlineAiOpen = true;
    }

    /// <summary>Closes the inline AI command bar, cancelling any in-flight generation and clearing transient preview state.</summary>
    public void CloseInlineAi()
    {
        CancelInlineAi();
        IsInlineAiOpen = false;
        InlineAiError = null;
        InlineAiResponse = null;
        InlineAiProposedContent = null;
    }

    /// <summary>Cancels any in-flight inline AI generation request.</summary>
    public void CancelInlineAi()
    {
        var cts = Interlocked.Exchange(ref _inlineAiCts, null);
        if (cts is not null)
        {
            try
            {
                cts.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }
            finally
            {
                cts.Dispose();
            }
        }

        IsInlineAiBusy = false;
    }

    /// <summary>Applies <see cref="InlineAiProposedContent"/> to <see cref="Text"/> cleanly and closes the inline AI bar.</summary>
    public bool AcceptInlineAiEdit()
    {
        if (_disposed || IsReadOnly || InlineAiProposedContent is not { } proposed)
        {
            return false;
        }

        ApplyEditorText(proposed);
        InlineAiProposedContent = null;
        InlineAiResponse = null;
        InlineAiError = null;
        IsInlineAiOpen = false;
        return true;
    }

    /// <summary>Submits the current <see cref="InlineAiPrompt"/> to <see cref="InlineAiHandler"/>.</summary>
    public async Task<bool> SubmitInlineAiAsync(string? selectedText = null, CancellationToken ct = default)
    {
        if (_disposed)
        {
            return false;
        }

        var prompt = InlineAiPrompt.Trim();
        if (prompt.Length == 0)
        {
            return false;
        }

        if (InlineAiHandler is not { } handler)
        {
            InlineAiError = AppLangResources.Get(AppLangResourceKind.InlineAiNoProviderHint);
            return false;
        }

        CancelInlineAi();

        var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var previous = Interlocked.Exchange(ref _inlineAiCts, linkedCts);
        previous?.Dispose();

        var mode = NormalizeInlineAiMode(InlineAiMode);
        InlineAiMode = mode;
        IsInlineAiBusy = true;
        InlineAiError = null;
        InlineAiResponse = null;
        InlineAiProposedContent = null;

        var effectiveSelection = selectedText ?? InlineAiSelectionText;
        var streamed = new StringBuilder();
        var request = new AwInlineAiRequest(
            Mode: mode,
            Prompt: prompt,
            FilePath: Location.DisplayPath,
            LanguageId: LanguageId,
            FullText: Text,
            SelectedText: effectiveSelection,
            CursorLine: CursorLine,
            OnStreamChunk: chunk =>
            {
                if (string.IsNullOrEmpty(chunk) || linkedCts.IsCancellationRequested || _disposed)
                {
                    return;
                }

                string snapshot;
                lock (streamed)
                {
                    streamed.Append(chunk);
                    snapshot = streamed.ToString();
                }

                PostToUi(() =>
                {
                    if (!_disposed && ReferenceEquals(_inlineAiCts, linkedCts))
                    {
                        InlineAiResponse = snapshot;
                    }
                });
            });

        try
        {
            var result = await handler(request, linkedCts.Token);
            if (_disposed || linkedCts.IsCancellationRequested)
            {
                return false;
            }

            if (result.Succeeded)
            {
                if (result.ResponseText is not null)
                {
                    InlineAiResponse = result.ResponseText;
                }

                if (string.Equals(mode, "edit", StringComparison.OrdinalIgnoreCase) && result.ProposedContent is not null)
                {
                    InlineAiProposedContent = result.ProposedContent;
                }

                InlineAiError = null;
                return true;
            }

            InlineAiError = string.IsNullOrWhiteSpace(result.ErrorMessage)
                ? "Inline AI request failed."
                : result.ErrorMessage;
            return false;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
        catch (Exception e)
        {
            // Pluggable AI provider delegates may fail with transport, parsing, or runtime errors; surface them in the inline bar.
            InlineAiError = e.Message;
            return false;
        }
        finally
        {
            var active = Interlocked.CompareExchange(ref _inlineAiCts, null, linkedCts);
            if (ReferenceEquals(active, linkedCts))
            {
                IsInlineAiBusy = false;
            }

            linkedCts.Dispose();
        }
    }

    /// <summary>
    /// Schedules a debounced Tab ghost-text inline completion request at the given cursor position.
    /// Cancels any previous pending completion request.
    /// </summary>
    public void ScheduleInlineCompletion(int cursorLine, int cursorColumn, int cursorOffset)
    {
        if (_disposed || !IsGhostCompletionAllowed || InlineCompletionHandler is null)
        {
            DismissGhostCompletion();
            return;
        }

        var text = Text ?? string.Empty;
        var clampedOffset = Math.Clamp(cursorOffset, 0, text.Length);
        var prefix = ExtractCompletionPrefix(text, clampedOffset);
        if (string.IsNullOrWhiteSpace(prefix))
        {
            DismissGhostCompletion();
            return;
        }

        CancelGhostCompletionRequest();
        ClearGhostCompletionVisual();

        var requestId = Volatile.Read(ref _ghostCompletionRequestId);
        var cts = new CancellationTokenSource();
        var previous = Interlocked.Exchange(ref _ghostCompletionCts, cts);
        previous?.Dispose();

        var debounceMs = Math.Clamp(AutoCompleteDebounceMs, 0, InlineAiSettings.MaxAutoCompleteDebounceMs);
        _ = RunDebouncedInlineCompletionAsync(requestId, cursorLine, cursorColumn, clampedOffset, debounceMs, cts);
    }

    /// <summary>
    /// Triggers a Tab ghost-text inline completion request immediately against <see cref="InlineCompletionHandler"/>.
    /// </summary>
    public async Task<string?> TriggerInlineCompletionAsync(
        int cursorLine,
        int cursorColumn,
        int cursorOffset,
        int candidateIndex = 0,
        IReadOnlyList<string>? previousCandidates = null,
        CancellationToken ct = default)
    {
        if (_disposed || IsReadOnly || InlineCompletionHandler is not { } handler)
        {
            return null;
        }

        var text = Text ?? string.Empty;
        var clampedOffset = Math.Clamp(cursorOffset, 0, text.Length);
        var prefix = ExtractCompletionPrefix(text, clampedOffset);
        if (string.IsNullOrWhiteSpace(prefix))
        {
            return null;
        }

        var suffix = ExtractCompletionSuffix(text, clampedOffset);
        var safeLine = Math.Max(1, cursorLine);
        var safeCol = Math.Max(1, cursorColumn);

        CancelGhostCompletionRequest();
        var requestId = Volatile.Read(ref _ghostCompletionRequestId);
        var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var previous = Interlocked.Exchange(ref _ghostCompletionCts, linkedCts);
        previous?.Dispose();

        try
        {
            return await ExecuteInlineCompletionCoreAsync(
                handler,
                requestId,
                safeLine,
                safeCol,
                clampedOffset,
                prefix,
                suffix,
                candidateIndex,
                previousCandidates,
                linkedCts.Token);
        }
        finally
        {
            var active = Interlocked.CompareExchange(ref _ghostCompletionCts, null, linkedCts);
            if (ReferenceEquals(active, linkedCts))
            {
                IsGhostCompletionLoading = false;
            }

            linkedCts.Dispose();
        }
    }

    /// <summary>
    /// Inserts the active <see cref="GhostCompletionText"/> at the completion anchor offset, advances cursor
    /// coordinates, and clears the ghost suggestion.
    /// </summary>
    public bool AcceptGhostCompletion()
    {
        if (_disposed || IsReadOnly || !HasGhostCompletion)
        {
            return false;
        }

        var completion = GhostCompletionText!;
        var anchorOffset = Math.Clamp(_ghostAnchorOffset, 0, Text.Length);
        var anchorLine = _ghostAnchorLine;
        var anchorCol = _ghostAnchorColumn;

        DismissGhostCompletion();

        var updated = Text.Insert(anchorOffset, completion);
        ApplyEditorText(updated);

        var (nextLine, nextCol) = AdvanceCursor(anchorLine, anchorCol, completion);
        CursorLine = nextLine;
        CursorColumn = nextCol;
        return true;
    }

    /// <summary>
    /// Cycles to the next ghost-text completion candidate, fetching an alternate candidate from
    /// <see cref="InlineCompletionHandler"/> up to <c>3</c> candidates when needed.
    /// </summary>
    public async Task<string?> CycleGhostCompletionAsync(CancellationToken ct = default)
    {
        if (_disposed || !HasGhostCompletion)
        {
            return null;
        }

        if (_ghostCandidateIndex + 1 < _ghostCandidates.Count)
        {
            _ghostCandidateIndex++;
            GhostCompletionText = _ghostCandidates[_ghostCandidateIndex];
            OnPropertyChanged(nameof(GhostCompletionCandidateIndex));
            OnPropertyChanged(nameof(GhostCompletionHintText));
            return GhostCompletionText;
        }

        if (_ghostCandidates.Count < MaxGhostCompletionCandidates
            && InlineCompletionHandler is not null
            && !IsGhostCompletionLoading)
        {
            IReadOnlyList<string> existing = [.. _ghostCandidates];
            var fetched = await TriggerInlineCompletionAsync(
                _ghostAnchorLine,
                _ghostAnchorColumn,
                _ghostAnchorOffset,
                candidateIndex: existing.Count,
                previousCandidates: existing,
                ct: ct);
            if (!string.IsNullOrEmpty(fetched))
            {
                return fetched;
            }
        }

        if (_ghostCandidates.Count > 1)
        {
            _ghostCandidateIndex = 0;
            GhostCompletionText = _ghostCandidates[0];
            OnPropertyChanged(nameof(GhostCompletionCandidateIndex));
            OnPropertyChanged(nameof(GhostCompletionHintText));
            return GhostCompletionText;
        }

        return GhostCompletionText;
    }

    /// <summary>Cancels any pending inline completion request and clears the visible ghost suggestion.</summary>
    public void DismissGhostCompletion()
    {
        CancelGhostCompletionRequest();
        ClearGhostCompletionVisual();
    }

    /// <summary>Toggles the current-file editor AI chat side panel.</summary>
    public void ToggleEditorChat()
    {
        if (_disposed)
        {
            return;
        }

        IsEditorChatOpen = !IsEditorChatOpen;
    }

    /// <summary>
    /// Submits <see cref="EditorChatInput"/> with conversation history and optional current-file context to
    /// <see cref="EditorChatHandler"/>, streaming assistant deltas into <see cref="EditorChatTurns"/>.
    /// </summary>
    public async Task<bool> SubmitEditorChatAsync(CancellationToken ct = default)
    {
        if (_disposed || IsEditorChatStreaming)
        {
            return false;
        }

        var message = EditorChatInput.Trim();
        if (message.Length == 0)
        {
            return false;
        }

        if (EditorChatHandler is not { } handler)
        {
            EditorChatError = AppLangResources.Get(AppLangResourceKind.InlineAiNoProviderHint);
            return false;
        }

        var history = new List<AwEditorChatTurn>(EditorChatTurns.Count);
        foreach (var turn in EditorChatTurns)
        {
            if (!string.IsNullOrWhiteSpace(turn.Content))
            {
                history.Add(turn with { IsStreaming = false });
            }
        }

        CancelEditorChat();

        EditorChatInput = string.Empty;
        EditorChatError = null;
        EditorChatTurns.Add(new AwEditorChatTurn("user", message, IsStreaming: false));
        var assistantIndex = EditorChatTurns.Count;
        EditorChatTurns.Add(new AwEditorChatTurn("assistant", string.Empty, IsStreaming: true));
        OnPropertyChanged(nameof(HasEditorChatTurns));
        OnPropertyChanged(nameof(EditorChatTurns));

        var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var previous = Interlocked.Exchange(ref _editorChatCts, linkedCts);
        previous?.Dispose();
        IsEditorChatStreaming = true;

        var streamed = new StringBuilder(256);
        var request = new AwEditorChatRequest(
            History: history,
            UserMessage: message,
            FilePath: Location.DisplayPath,
            LanguageId: LanguageId,
            DocumentText: Text,
            SelectedText: EditorChatSelectionText ?? string.Empty,
            CursorLine: CursorLine,
            IncludeFileContext: EditorChatIncludeFileContext,
            OnStreamChunk: chunk =>
            {
                if (string.IsNullOrEmpty(chunk) || linkedCts.IsCancellationRequested || _disposed)
                {
                    return;
                }

                string snapshot;
                lock (streamed)
                {
                    streamed.Append(chunk);
                    snapshot = streamed.ToString();
                }

                PostToUi(() =>
                {
                    if (!_disposed && ReferenceEquals(_editorChatCts, linkedCts) && assistantIndex < EditorChatTurns.Count)
                    {
                        EditorChatTurns[assistantIndex] = new AwEditorChatTurn("assistant", snapshot, IsStreaming: true);
                        OnPropertyChanged(nameof(EditorChatTurns));
                    }
                });
            });

        try
        {
            var finalReply = await handler(request, linkedCts.Token);
            if (_disposed || linkedCts.IsCancellationRequested)
            {
                FinalizeAssistantTurn(assistantIndex, streamed, removeIfEmpty: true);
                return false;
            }

            string resolvedText;
            if (!string.IsNullOrEmpty(finalReply))
            {
                resolvedText = finalReply;
            }
            else
            {
                lock (streamed)
                {
                    resolvedText = streamed.ToString();
                }
            }

            if (assistantIndex < EditorChatTurns.Count)
            {
                if (resolvedText.Length > 0)
                {
                    EditorChatTurns[assistantIndex] = new AwEditorChatTurn("assistant", resolvedText, IsStreaming: false);
                }
                else
                {
                    EditorChatTurns.RemoveAt(assistantIndex);
                }
            }

            EditorChatError = null;
            OnPropertyChanged(nameof(HasEditorChatTurns));
            OnPropertyChanged(nameof(EditorChatTurns));
            return true;
        }
        catch (OperationCanceledException)
        {
            FinalizeAssistantTurn(assistantIndex, streamed, removeIfEmpty: true);
            return false;
        }
        catch (Exception e)
        {
            // Pluggable chat handlers may fail with transport, auth, or budget errors; surface them in the chat panel.
            EditorChatError = e.Message;
            FinalizeAssistantTurn(assistantIndex, streamed, removeIfEmpty: true);
            return false;
        }
        finally
        {
            var active = Interlocked.CompareExchange(ref _editorChatCts, null, linkedCts);
            if (ReferenceEquals(active, linkedCts))
            {
                IsEditorChatStreaming = false;
            }

            ClearStreamingFlagsOnTurns();
            linkedCts.Dispose();
        }
    }

    /// <summary>Cancels any in-flight current-file AI chat response.</summary>
    public void CancelEditorChat()
    {
        var cts = Interlocked.Exchange(ref _editorChatCts, null);
        if (cts is not null)
        {
            try
            {
                cts.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }
            finally
            {
                cts.Dispose();
            }
        }

        IsEditorChatStreaming = false;
        ClearStreamingFlagsOnTurns();
    }

    /// <summary>Cancels any streaming reply and clears all turns and errors from the editor AI chat panel.</summary>
    public void ClearEditorChat()
    {
        CancelEditorChat();
        EditorChatTurns.Clear();
        EditorChatError = null;
        OnPropertyChanged(nameof(HasEditorChatTurns));
        OnPropertyChanged(nameof(EditorChatTurns));
    }

    public void ZoomInMedia(double factor = 1.25)
    {
        IsImageFit = false;
        MediaZoom = Math.Clamp(MediaZoom * factor, 0.1, 16.0);
    }

    public void ZoomOutMedia(double factor = 1.25)
    {
        IsImageFit = false;
        MediaZoom = Math.Clamp(MediaZoom / factor, 0.1, 16.0);
    }

    public void SetMediaActualSize()
    {
        IsImageFit = false;
        MediaZoom = 1.0;
        MediaViewportResetRequested?.Invoke();
    }

    public void SetMediaFit()
    {
        IsImageFit = true;
        MediaZoom = 1.0;
        MediaViewportResetRequested?.Invoke();
    }

    public void UpdateMediaFileSize(long bytes)
    {
        if (bytes >= 0)
        {
            FileSizeBytes = bytes;
        }
    }

    public void RequestGoToLine(int line, int? column = null)
    {
        var clampedLine = Math.Max(1, line);
        CursorLine = clampedLine;
        if (column is { } col)
        {
            CursorColumn = Math.Max(1, col);
        }

        LineNavigationRequested?.Invoke(clampedLine, column);
    }

    public bool TrySubmitGoToLineInput()
    {
        if (string.IsNullOrWhiteSpace(GoToLineInput))
        {
            return false;
        }

        var parts = GoToLineInput.Trim().Split(':', StringSplitOptions.RemoveEmptyEntries);
        if (!int.TryParse(parts[0], out var line) || line < 1)
        {
            return false;
        }

        int? col = null;
        if (parts.Length > 1 && int.TryParse(parts[1], out var parsedCol) && parsedCol >= 1)
        {
            col = parsedCol;
        }

        RequestGoToLine(line, col);
        IsGoToLineOpen = false;
        return true;
    }

    /// <summary>Attaches a <see cref="LanguageClient"/> to a live <see cref="CodeEditor"/> instance.</summary>
    public IDisposable? AttachLanguageClientTo(CodeEditor editor)
    {
        ArgumentNullException.ThrowIfNull(editor);
        _lspBinding?.Dispose();
        _lspBinding = null;
        IsLspAttached = false;

        if (LanguageClient is null)
        {
            return null;
        }

        var uri = LspDocumentUri ?? BuildDefaultDocumentUri(Location.FilePath);
        _lspBinding = editor.AttachLanguageClient(LanguageClient, uri, LanguageId);
        IsLspAttached = true;
        return _lspBinding;
    }

    /// <summary>Computes the aspect-ratio-preserving pixel box inside <paramref name="maxWidth"/> x <paramref name="maxHeight"/>.</summary>
    public static (float Width, float Height) ComputeAspectFitSize(
        int mediaWidth,
        int mediaHeight,
        float maxWidth,
        float maxHeight)
    {
        if (maxWidth <= 0 || maxHeight <= 0)
        {
            return (0f, 0f);
        }

        var aspect = mediaWidth > 0 && mediaHeight > 0
            ? (double)mediaWidth / mediaHeight
            : 16.0 / 9.0;

        var width = maxWidth;
        var height = (float)(width / aspect);
        if (height > maxHeight)
        {
            height = maxHeight;
            width = (float)(height * aspect);
        }

        return (Math.Max(1f, width), Math.Max(1f, height));
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        CancelInlineAi();
        DismissGhostCompletion();
        CancelEditorChat();
        StopLocalWatch();
        _lspBinding?.Dispose();
        _lspBinding = null;
        IsLspAttached = false;
        ImageBytes = null;
        _rawNonUtf8Bytes = null;
        _pendingDiskRawBytes = null;
        _lastDiskHash = null;
        _pendingDiskHash = null;
        Text = string.Empty;
        SavedText = string.Empty;
        PendingRemoteContent = null;
        PendingDiskContent = null;
        HasDiskChanged = false;
        GitLineChanges = [];
        _markdownChecklistItems = [];
        CompletedChecklistCount = 0;
        _markdownFrontmatter = null;
        EditorChatTurns.Clear();
        MediaSource = null;
        (MediaController as IDisposable)?.Dispose();
        MediaController = null;
        SaveHandler = null;
        RemoteRefreshHandler = null;
        InlineAiHandler = null;
        InlineCompletionHandler = null;
        EditorChatHandler = null;
        UiThreadDispatcher = null;
        LanguageClient = null;
    }

    partial void OnTextChanged(string value)
    {
        LineCount = AwCodeFileText.CountLines(value);
        if (Kind is AwFileKind.Code or AwFileKind.Markdown or AwFileKind.Svg)
        {
            FileSizeBytes = Encoding.UTF8.GetByteCount(value) + (_hasBom ? 3 : 0);
        }

        if (Kind == AwFileKind.Markdown)
        {
            RefreshMarkdownMetadata(value);
        }
    }

    private void RefreshMarkdownMetadata(string value)
    {
        var items = AwMarkdownDocumentHelpers.ParseChecklists(value);
        var completed = 0;
        for (var i = 0; i < items.Count; i++)
        {
            if (items[i].IsChecked)
            {
                completed++;
            }
        }

        _markdownChecklistItems = items;
        CompletedChecklistCount = completed;
        _markdownFrontmatter = AwMarkdownDocumentHelpers.ExtractFrontmatter(value);

        OnPropertyChanged(nameof(MarkdownChecklistItems));
        OnPropertyChanged(nameof(HasMarkdownChecklists));
        OnPropertyChanged(nameof(CompletedChecklistCount));
        OnPropertyChanged(nameof(MarkdownFrontmatter));
    }

    partial void OnImageBytesChanged(byte[]? value)
    {
        if (value is not { Length: > 0 })
        {
            return;
        }

        FileSizeBytes = value.Length;
        if (AwImageProbe.TryRead(value) is { } info)
        {
            ImagePixelWidth = info.Width;
            ImagePixelHeight = info.Height;
            ImageFormatName = info.FormatName;
        }
    }

    private void ProbeLocalDiskMetadataIfPresent()
    {
        if (IsRemoteFile
            || Kind is not (AwFileKind.Code or AwFileKind.Markdown or AwFileKind.Svg)
            || string.IsNullOrWhiteSpace(Location.FilePath))
        {
            return;
        }

        try
        {
            var info = new FileInfo(Location.FilePath);
            if (!info.Exists || info.Length > MaxWatchReadBytes)
            {
                return;
            }

            var bytes = File.ReadAllBytes(info.FullName);
            _lastDiskHash = SHA256.HashData(bytes);
            _lastDiskLength = bytes.Length;
            FileSizeBytes = bytes.Length;

            if (AwCodeFileText.TryDecode(bytes, out var doc, out var encodingName))
            {
                _hasBom = doc.HasBom;
                _newLine = doc.NewLine;
                _rawNonUtf8Bytes = null;
                DetectedEncodingName = encodingName;
                HasEncodingWarning = false;
                CanConvertToUtf8 = false;
            }
            else
            {
                _hasBom = false;
                _newLine = "\n";
                _rawNonUtf8Bytes = bytes;
                DetectedEncodingName = encodingName;
                HasEncodingWarning = true;
                CanConvertToUtf8 = true;
                IsReadOnly = true;
                ReadOnlyReason = AppLangResources.Get(AppLangResourceKind.MdReadOnlyNotUtf8);
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
        }
    }

    private void OnLocalWatcherEvent(object sender, FileSystemEventArgs e)
    {
        if (!MatchesWatchedFileName(e.FullPath))
        {
            return;
        }

        ScheduleLocalWatchRefresh();
    }

    private void OnLocalWatcherRenamed(object sender, RenamedEventArgs e)
    {
        if (!MatchesWatchedFileName(e.FullPath) && !MatchesWatchedFileName(e.OldFullPath))
        {
            return;
        }

        ScheduleLocalWatchRefresh();
    }

    private bool MatchesWatchedFileName(string? candidatePath)
    {
        if (string.IsNullOrWhiteSpace(candidatePath))
        {
            return false;
        }

        var expected = _watchedFileName;
        if (string.IsNullOrEmpty(expected))
        {
            return false;
        }

        return string.Equals(Path.GetFileName(candidatePath), expected, StringComparison.OrdinalIgnoreCase);
    }

    private void ScheduleLocalWatchRefresh()
    {
        if (_disposed || Environment.TickCount64 < Volatile.Read(ref _suppressLocalWatchUntilTick))
        {
            return;
        }

        lock (_watchGate)
        {
            if (_disposed || _localWatchDebounceTimer is null)
            {
                return;
            }

            try
            {
                _localWatchDebounceTimer.Change(LocalWatchDebounceDelay, Timeout.InfiniteTimeSpan);
            }
            catch (ObjectDisposedException)
            {
            }
        }
    }

    private void OnLocalWatchDebounceElapsed()
    {
        if (_disposed || Environment.TickCount64 < Volatile.Read(ref _suppressLocalWatchUntilTick))
        {
            return;
        }

        if (Interlocked.Exchange(ref _localReloadInFlight, 1) != 0)
        {
            return;
        }

        try
        {
            var path = Location.FilePath;
            if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
            {
                return;
            }

            var info = new FileInfo(path);
            if (!info.Exists || info.Length > MaxWatchReadBytes)
            {
                return;
            }

            var bytes = File.ReadAllBytes(path);
            var hash = SHA256.HashData(bytes);

            if (_lastDiskHash is { } known
                && _lastDiskLength == bytes.Length
                && CryptographicOperations.FixedTimeEquals(hash, known))
            {
                return;
            }

            PostToUi(() => ApplyExternalDiskBytes(bytes, hash));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
        }
        finally
        {
            Interlocked.Exchange(ref _localReloadInFlight, 0);
        }
    }

    private void ApplyExternalDiskBytes(byte[] bytes, byte[] hash)
    {
        if (_disposed)
        {
            return;
        }

        if (_lastDiskHash is { } known
            && _lastDiskLength == bytes.Length
            && CryptographicOperations.FixedTimeEquals(hash, known))
        {
            return;
        }

        if (Kind == AwFileKind.Image)
        {
            _lastDiskHash = hash;
            _lastDiskLength = bytes.Length;
            ImageBytes = bytes;
            DiskContentReloaded?.Invoke();
            return;
        }

        var isUtf8 = AwCodeFileText.TryDecode(bytes, out var doc, out var encodingName);
        var incomingText = isUtf8 ? doc.Text : AwCodeFileText.DecodeNonUtf8BestEffort(bytes, string.Empty);

        if (!HasUnsavedChanges)
        {
            _lastDiskHash = hash;
            _lastDiskLength = bytes.Length;
            _hasBom = isUtf8 && doc.HasBom;
            _newLine = isUtf8 ? doc.NewLine : "\n";
            FileSizeBytes = bytes.Length;
            DetectedEncodingName = encodingName;
            if (isUtf8)
            {
                _rawNonUtf8Bytes = null;
                HasEncodingWarning = false;
                CanConvertToUtf8 = false;
            }
            else
            {
                _rawNonUtf8Bytes = bytes;
                HasEncodingWarning = true;
                CanConvertToUtf8 = true;
                IsReadOnly = true;
                ReadOnlyReason = AppLangResources.Get(AppLangResourceKind.MdReadOnlyNotUtf8);
            }

            SavedText = incomingText;
            Text = incomingText;
            LineCount = AwCodeFileText.CountLines(incomingText);
            ClearPendingDiskConflict();
            DiskContentReloaded?.Invoke();
            return;
        }

        if (string.Equals(incomingText, Text, StringComparison.Ordinal))
        {
            _lastDiskHash = hash;
            _lastDiskLength = bytes.Length;
            _hasBom = isUtf8 && doc.HasBom;
            _newLine = isUtf8 ? doc.NewLine : "\n";
            FileSizeBytes = bytes.Length;
            SavedText = incomingText;
            ClearPendingDiskConflict();
            return;
        }

        _pendingDiskHash = hash;
        _pendingDiskLength = bytes.Length;
        _pendingDiskHasBom = isUtf8 && doc.HasBom;
        _pendingDiskNewLine = isUtf8 ? doc.NewLine : "\n";
        _pendingDiskIsUtf8 = isUtf8;
        _pendingDiskEncodingName = encodingName;
        _pendingDiskRawBytes = isUtf8 ? null : bytes;
        PendingDiskContent = incomingText;
        DiskConflictMessage = $"File \"{Location.Label}\" changed on disk while you have unsaved edits.";
        HasDiskChanged = true;
    }

    private void ClearPendingDiskConflict()
    {
        _pendingDiskHash = null;
        _pendingDiskLength = -1;
        _pendingDiskRawBytes = null;
        PendingDiskContent = null;
        DiskConflictMessage = null;
        HasDiskChanged = false;
    }

    private void PostToUi(Action action)
    {
        if (UiThreadDispatcher is { } dispatcher)
        {
            dispatcher(action);
            return;
        }

        if (_watchSyncContext is { } syncContext)
        {
            syncContext.Post(static state => ((Action)state!)(), action);
            return;
        }

        action();
    }

    private static Uri BuildDefaultDocumentUri(string path)
    {
        if (!string.IsNullOrWhiteSpace(path))
        {
            try
            {
                return new Uri(Path.GetFullPath(path));
            }
            catch (Exception e) when (e is ArgumentException or UriFormatException or NotSupportedException)
            {
            }
        }

        return new Uri("file:///untitled");
    }

    partial void OnAutoCompleteEnabledChanged(bool value)
    {
        if (!value || !IsGhostCompletionAllowed)
        {
            DismissGhostCompletion();
        }
    }

    partial void OnAutoCompleteAllowRemoteChanged(bool value)
    {
        if (!IsGhostCompletionAllowed)
        {
            DismissGhostCompletion();
        }
    }

    private async Task RunDebouncedInlineCompletionAsync(
        int requestId,
        int cursorLine,
        int cursorColumn,
        int cursorOffset,
        int debounceMs,
        CancellationTokenSource cts)
    {
        try
        {
            if (debounceMs > 0)
            {
                await Task.Delay(debounceMs, cts.Token);
            }

            if (_disposed
                || cts.IsCancellationRequested
                || requestId != Volatile.Read(ref _ghostCompletionRequestId)
                || !IsGhostCompletionAllowed
                || InlineCompletionHandler is not { } handler)
            {
                return;
            }

            var text = Text ?? string.Empty;
            var clampedOffset = Math.Clamp(cursorOffset, 0, text.Length);
            var prefix = ExtractCompletionPrefix(text, clampedOffset);
            if (string.IsNullOrWhiteSpace(prefix))
            {
                return;
            }

            var suffix = ExtractCompletionSuffix(text, clampedOffset);
            await ExecuteInlineCompletionCoreAsync(
                handler,
                requestId,
                Math.Max(1, cursorLine),
                Math.Max(1, cursorColumn),
                clampedOffset,
                prefix,
                suffix,
                candidateIndex: 0,
                previousCandidates: null,
                cts.Token);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception)
        {
            // Never crash typing flow due to background completion failures.
        }
        finally
        {
            var active = Interlocked.CompareExchange(ref _ghostCompletionCts, null, cts);
            if (ReferenceEquals(active, cts))
            {
                PostToUi(() =>
                {
                    if (!_disposed && requestId == Volatile.Read(ref _ghostCompletionRequestId))
                    {
                        IsGhostCompletionLoading = false;
                    }
                });
            }

            cts.Dispose();
        }
    }

    private async Task<string?> ExecuteInlineCompletionCoreAsync(
        Func<AwInlineCompletionRequest, CancellationToken, Task<string?>> handler,
        int requestId,
        int cursorLine,
        int cursorColumn,
        int cursorOffset,
        string prefix,
        string suffix,
        int candidateIndex,
        IReadOnlyList<string>? previousCandidates,
        CancellationToken ct)
    {
        IsGhostCompletionLoading = true;
        var request = new AwInlineCompletionRequest(
            FilePath: Location.DisplayPath,
            LanguageId: LanguageId,
            Prefix: prefix,
            Suffix: suffix,
            CursorLine: cursorLine,
            CursorColumn: cursorColumn,
            CandidateIndex: candidateIndex,
            PreviousCandidates: previousCandidates);

        try
        {
            var completion = await handler(request, ct);
            if (_disposed
                || ct.IsCancellationRequested
                || requestId != Volatile.Read(ref _ghostCompletionRequestId))
            {
                return null;
            }

            if (string.IsNullOrEmpty(completion))
            {
                return null;
            }

            _ghostAnchorOffset = Math.Clamp(cursorOffset, 0, Text.Length);
            _ghostAnchorLine = cursorLine;
            _ghostAnchorColumn = cursorColumn;

            if (candidateIndex <= 0 || previousCandidates is not { Count: > 0 })
            {
                _ghostCandidates.Clear();
                _ghostCandidates.Add(completion);
                _ghostCandidateIndex = 0;
            }
            else
            {
                _ghostCandidates.Clear();
                _ghostCandidates.AddRange(previousCandidates);
                var existingIdx = _ghostCandidates.FindIndex(c => string.Equals(c, completion, StringComparison.Ordinal));
                if (existingIdx >= 0)
                {
                    _ghostCandidateIndex = existingIdx;
                }
                else
                {
                    _ghostCandidates.Add(completion);
                    _ghostCandidateIndex = _ghostCandidates.Count - 1;
                }
            }

            var applied = _ghostCandidates[_ghostCandidateIndex];
            GhostCompletionText = applied;
            OnPropertyChanged(nameof(GhostCompletionCandidateCount));
            OnPropertyChanged(nameof(GhostCompletionCandidateIndex));
            OnPropertyChanged(nameof(GhostCompletionHintText));
            return applied;
        }
        catch (OperationCanceledException)
        {
            return null;
        }
        catch (Exception)
        {
            // Background completion failures fail silently without disrupting editing.
            return null;
        }
    }

    private void CancelGhostCompletionRequest()
    {
        Interlocked.Increment(ref _ghostCompletionRequestId);
        var cts = Interlocked.Exchange(ref _ghostCompletionCts, null);
        if (cts is not null)
        {
            try
            {
                cts.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }
            finally
            {
                cts.Dispose();
            }
        }

        IsGhostCompletionLoading = false;
    }

    private void ClearGhostCompletionVisual()
    {
        var hadAny = _ghostCandidates.Count > 0 || GhostCompletionText is not null;
        _ghostCandidates.Clear();
        _ghostCandidateIndex = 0;
        GhostCompletionText = null;
        if (hadAny)
        {
            OnPropertyChanged(nameof(GhostCompletionCandidateCount));
            OnPropertyChanged(nameof(GhostCompletionCandidateIndex));
            OnPropertyChanged(nameof(GhostCompletionHintText));
        }
    }

    private void FinalizeAssistantTurn(int assistantIndex, StringBuilder streamed, bool removeIfEmpty)
    {
        if (assistantIndex < 0 || assistantIndex >= EditorChatTurns.Count)
        {
            return;
        }

        string partial;
        lock (streamed)
        {
            partial = streamed.ToString();
        }

        var existing = EditorChatTurns[assistantIndex].Content;
        var resolved = !string.IsNullOrEmpty(existing) ? existing : partial;
        if (removeIfEmpty && string.IsNullOrEmpty(resolved))
        {
            EditorChatTurns.RemoveAt(assistantIndex);
        }
        else
        {
            EditorChatTurns[assistantIndex] = new AwEditorChatTurn("assistant", resolved, IsStreaming: false);
        }

        OnPropertyChanged(nameof(HasEditorChatTurns));
        OnPropertyChanged(nameof(EditorChatTurns));
    }

    private void ClearStreamingFlagsOnTurns()
    {
        var changed = false;
        for (var i = 0; i < EditorChatTurns.Count; i++)
        {
            if (EditorChatTurns[i].IsStreaming)
            {
                EditorChatTurns[i] = EditorChatTurns[i] with { IsStreaming = false };
                changed = true;
            }
        }

        if (changed)
        {
            OnPropertyChanged(nameof(EditorChatTurns));
        }
    }

    private static string ExtractCompletionPrefix(string text, int offset)
    {
        if (offset <= 0 || text.Length == 0)
        {
            return string.Empty;
        }

        var start = Math.Max(0, offset - GhostCompletionMaxPrefixChars);
        return text[start..offset];
    }

    private static string ExtractCompletionSuffix(string text, int offset)
    {
        if (offset >= text.Length || text.Length == 0)
        {
            return string.Empty;
        }

        var length = Math.Min(GhostCompletionMaxSuffixChars, text.Length - offset);
        return text.Substring(offset, length);
    }

    private static (int Line, int Column) AdvanceCursor(int startLine, int startColumn, string inserted)
    {
        if (string.IsNullOrEmpty(inserted))
        {
            return (startLine, startColumn);
        }

        var normalized = inserted.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');
        var lastNewLine = normalized.LastIndexOf('\n');
        if (lastNewLine < 0)
        {
            return (startLine, startColumn + normalized.Length);
        }

        var lineDelta = 0;
        for (var i = 0; i < normalized.Length; i++)
        {
            if (normalized[i] == '\n')
            {
                lineDelta++;
            }
        }

        var trailingCols = normalized.Length - lastNewLine - 1;
        return (startLine + lineDelta, 1 + trailingCols);
    }

    private static string NormalizeInlineAiMode(string? mode) =>
        string.Equals(mode?.Trim(), "ask", StringComparison.OrdinalIgnoreCase) ? "ask" : "edit";
}
