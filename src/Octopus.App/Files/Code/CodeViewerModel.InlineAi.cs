using System.Text;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Octopus.Agents.Providers;
using Octopus.App.Composition;
using Octopus.App.Localization;
using Octopus.App.Shell;
using TKCode.Arc.Editor;

namespace Octopus.App.Files.Code;

public sealed partial class CodeViewerModel
{
    private int _documentRevision;
    private InlineAiSnapshot? _inlineAiSnapshot;
    private bool _inlineAiHasCompletedEdit;
    private bool _applyingInlineAiEdit;
    private CancellationTokenSource? _inlineAiStreamCts;
    private CancellationTokenSource? _inlineAiProviderCts;

    /// <summary>Reads the editor's current selection (set by <see cref="CodeViewerView"/>).</summary>
    public Func<TextSelection?>? ReadSelection { get; set; }

    /// <summary>Applies a single undo-safe edit via <c>CodeEditor.ExecuteEdits</c> (set by <see cref="CodeViewerView"/>).</summary>
    public Func<TextRange, string, bool>? ApplyEditorEdit { get; set; }

    /// <summary>Copies text to the OS clipboard (set by <see cref="CodeViewerView"/>).</summary>
    public Func<string, Task>? CopyTextAsync { get; set; }

    /// <summary>Resolves <see cref="IInlineAiClient"/>; overridable in unit tests.</summary>
    internal Func<IInlineAiClient?>? ResolveInlineAiClient { get; set; }

    /// <summary>Resolves <see cref="ISettingsNavigator"/>; overridable in unit tests.</summary>
    internal Func<ISettingsNavigator?>? ResolveSettingsNavigator { get; set; }

    internal int DocumentRevision => _documentRevision;
    internal InlineAiSnapshot? CapturedInlineAiSnapshot => _inlineAiSnapshot;

    [ObservableProperty] public partial bool IsInlineAiOpen { get; set; }
    [ObservableProperty] public partial InlineAiMode InlineAiMode { get; set; } = InlineAiMode.Edit;
    [ObservableProperty] public partial string InlineAiPrompt { get; set; } = "";
    [ObservableProperty] public partial string InlineAiProviderLabel { get; private set; } = "";
    [ObservableProperty] public partial bool HasInlineAiProvider { get; private set; }
    [ObservableProperty] public partial bool IsInlineAiProviderChecked { get; private set; }
    [ObservableProperty] public partial bool IsInlineAiStreaming { get; private set; }
    [ObservableProperty] public partial string InlineAiOriginalText { get; private set; } = "";
    [ObservableProperty] public partial string InlineAiProposedText { get; private set; } = "";
    [ObservableProperty] public partial string InlineAiAnswerText { get; private set; } = "";
    [ObservableProperty] public partial string InlineAiError { get; private set; } = "";
    [ObservableProperty] public partial bool IsInlineAiDocumentStale { get; private set; }
    [ObservableProperty] public partial bool HasInlineAiDiffReview { get; private set; }
    [ObservableProperty] public partial bool InlineAiAnswerCopied { get; private set; }

    public event Action? InlineAiOpened;
    public event Action? InlineAiClosed;
    public event Action? InlineAiDiffUpdated;

    public bool ShowInlineAiButton => ShowCodeEditor && IsEditing;
    public bool IsInlineAiEditMode => InlineAiMode == InlineAiMode.Edit;
    public bool IsInlineAiAskMode => InlineAiMode == InlineAiMode.Ask;
    public bool HasInlineAiError => !string.IsNullOrEmpty(InlineAiError);
    public bool ShowInlineAiNoProviderHint => IsInlineAiOpen && IsInlineAiProviderChecked && !HasInlineAiProvider;
    public bool ShowInlineAiDiffOverlay => IsInlineAiOpen && IsInlineAiEditMode && HasInlineAiDiffReview;
    public bool ShowInlineAiAnswerOverlay => IsInlineAiOpen && IsInlineAiAskMode && (IsInlineAiStreaming || InlineAiAnswerText.Length > 0);
    public bool CanSubmitInlineAi => IsInlineAiOpen && !IsInlineAiStreaming && HasInlineAiProvider && !string.IsNullOrWhiteSpace(InlineAiPrompt);
    public bool CanAcceptInlineAi => ShowInlineAiDiffOverlay && !IsInlineAiStreaming && !IsInlineAiDocumentStale && _inlineAiSnapshot is not null && _inlineAiHasCompletedEdit;
    public bool CanRetryInlineAi => IsInlineAiOpen && !IsInlineAiStreaming && HasInlineAiProvider && !string.IsNullOrWhiteSpace(InlineAiPrompt);

    public string InlineAiPromptPlaceholder => InlineAiMode == InlineAiMode.Edit
        ? AppLangResources.Get(AppLangResourceKind.InlineAiEditPlaceholder)
        : AppLangResources.Get(AppLangResourceKind.InlineAiAskPlaceholder);

    public string InlineAiSubmitLabel => InlineAiMode == InlineAiMode.Edit
        ? AppLangResources.Get(AppLangResourceKind.InlineAiSubmit)
        : AppLangResources.Get(AppLangResourceKind.InlineAiAskSubmit);

    public string InlineAiCopyLabel => InlineAiAnswerCopied
        ? AppLangResources.Get(AppLangResourceKind.InlineAiCopied)
        : AppLangResources.Get(AppLangResourceKind.InlineAiCopy);

    partial void OnIsInlineAiOpenChanged(bool value)
    {
        OnPropertyChanged(nameof(ShowInlineAiNoProviderHint));
        OnPropertyChanged(nameof(ShowInlineAiDiffOverlay));
        OnPropertyChanged(nameof(ShowInlineAiAnswerOverlay));
        OnPropertyChanged(nameof(CanSubmitInlineAi));
        OnPropertyChanged(nameof(CanAcceptInlineAi));
        OnPropertyChanged(nameof(CanRetryInlineAi));
    }

    partial void OnInlineAiModeChanged(InlineAiMode value)
    {
        OnPropertyChanged(nameof(IsInlineAiEditMode));
        OnPropertyChanged(nameof(IsInlineAiAskMode));
        OnPropertyChanged(nameof(InlineAiPromptPlaceholder));
        OnPropertyChanged(nameof(InlineAiSubmitLabel));
        OnPropertyChanged(nameof(ShowInlineAiDiffOverlay));
        OnPropertyChanged(nameof(ShowInlineAiAnswerOverlay));
        OnPropertyChanged(nameof(CanAcceptInlineAi));
    }

    partial void OnInlineAiPromptChanged(string value)
    {
        OnPropertyChanged(nameof(CanSubmitInlineAi));
        OnPropertyChanged(nameof(CanRetryInlineAi));
    }

    partial void OnHasInlineAiProviderChanged(bool value)
    {
        OnPropertyChanged(nameof(ShowInlineAiNoProviderHint));
        OnPropertyChanged(nameof(CanSubmitInlineAi));
        OnPropertyChanged(nameof(CanRetryInlineAi));
        OnProviderStateChangedForEditorChat();
    }

    partial void OnIsInlineAiProviderCheckedChanged(bool value)
    {
        OnPropertyChanged(nameof(ShowInlineAiNoProviderHint));
        OnProviderStateChangedForEditorChat();
    }

    partial void OnIsInlineAiStreamingChanged(bool value)
    {
        OnPropertyChanged(nameof(ShowInlineAiAnswerOverlay));
        OnPropertyChanged(nameof(CanSubmitInlineAi));
        OnPropertyChanged(nameof(CanAcceptInlineAi));
        OnPropertyChanged(nameof(CanRetryInlineAi));
    }

    partial void OnInlineAiAnswerTextChanged(string value) =>
        OnPropertyChanged(nameof(ShowInlineAiAnswerOverlay));

    partial void OnInlineAiErrorChanged(string value) =>
        OnPropertyChanged(nameof(HasInlineAiError));

    partial void OnIsInlineAiDocumentStaleChanged(bool value) =>
        OnPropertyChanged(nameof(CanAcceptInlineAi));

    partial void OnHasInlineAiDiffReviewChanged(bool value)
    {
        OnPropertyChanged(nameof(ShowInlineAiDiffOverlay));
        OnPropertyChanged(nameof(CanAcceptInlineAi));
    }

    partial void OnInlineAiAnswerCopiedChanged(bool value) =>
        OnPropertyChanged(nameof(InlineAiCopyLabel));

    [RelayCommand]
    private void OpenInlineAi()
    {
        if (!ShowCodeEditor || !IsEditing) return;
        ClearInlineCompletion();
        IsGoToLineOpen = false;
        IsInlineAiOpen = true;
        if (!IsInlineAiStreaming && !HasInlineAiDiffReview)
        {
            InlineAiError = "";
            IsInlineAiDocumentStale = false;
            InlineAiAnswerCopied = false;
        }
        _ = RefreshInlineAiProviderAsync();
        InlineAiOpened?.Invoke();
    }

    [RelayCommand]
    private void SetInlineAiEditMode()
    {
        if (InlineAiMode == InlineAiMode.Edit) return;
        CancelInlineAiStream();
        InlineAiMode = InlineAiMode.Edit;
        InlineAiError = "";
    }

    [RelayCommand]
    private void SetInlineAiAskMode()
    {
        if (InlineAiMode == InlineAiMode.Ask) return;
        CancelInlineAiStream();
        InlineAiMode = InlineAiMode.Ask;
        InlineAiError = "";
    }

    [RelayCommand]
    private void CancelInlineAiStream()
    {
        if (_inlineAiStreamCts is { } cts)
        {
            _inlineAiStreamCts = null;
            cts.Cancel();
            cts.Dispose();
        }
        IsInlineAiStreaming = false;
    }

    [RelayCommand]
    private void DiscardInlineAi()
    {
        CancelInlineAiStream();
        CancelProviderLookup();
        _inlineAiSnapshot = null;
        _inlineAiHasCompletedEdit = false;
        IsInlineAiDocumentStale = false;
        HasInlineAiDiffReview = false;
        InlineAiOriginalText = "";
        InlineAiProposedText = "";
        InlineAiAnswerText = "";
        InlineAiError = "";
        InlineAiAnswerCopied = false;
        IsInlineAiOpen = false;
        InlineAiClosed?.Invoke();
    }

    [RelayCommand]
    private void OpenInlineAiProvidersSettings()
    {
        var navigator = ResolveSettingsNavigator?.Invoke()
            ?? AppHost.Services.GetService(typeof(ISettingsNavigator)) as ISettingsNavigator;
        navigator?.OpenSettings("providers");
    }

    [RelayCommand]
    private async Task CopyInlineAiAnswerAsync()
    {
        if (string.IsNullOrEmpty(InlineAiAnswerText) || CopyTextAsync is null) return;
        await CopyTextAsync(InlineAiAnswerText);
        InlineAiAnswerCopied = true;
    }

    [RelayCommand]
    private Task RetryInlineAiAsync()
    {
        if (IsInlineAiStreaming) return Task.CompletedTask;
        IsInlineAiDocumentStale = false;
        InlineAiError = "";
        return SubmitInlineAiAsync();
    }

    [RelayCommand]
    private async Task SubmitInlineAiAsync()
    {
        if (!ShowCodeEditor || !IsEditing || IsInlineAiStreaming) return;
        var prompt = InlineAiPrompt.Trim();
        if (prompt.Length == 0) return;

        var client = GetInlineAiClient();
        if (client is null)
        {
            HasInlineAiProvider = false;
            IsInlineAiProviderChecked = true;
            return;
        }

        // Resolve provider if not checked yet so pill & availability are up to date.
        if (!IsInlineAiProviderChecked || !HasInlineAiProvider)
        {
            await RefreshInlineAiProviderAsync();
            if (!HasInlineAiProvider) return;
        }

        var fullText = ReadEditor?.Invoke() ?? Text;
        var selection = ReadSelection?.Invoke();
        var snapshot = InlineAiContextBuilder.Capture(fullText, selection, _documentRevision);
        _inlineAiSnapshot = snapshot;
        _inlineAiHasCompletedEdit = false;
        IsInlineAiDocumentStale = false;
        InlineAiError = "";
        InlineAiAnswerCopied = false;

        var mode = InlineAiMode;
        if (mode == InlineAiMode.Edit)
        {
            InlineAiOriginalText = snapshot.SelectedText;
            InlineAiProposedText = "";
            HasInlineAiDiffReview = true;
            InlineAiDiffUpdated?.Invoke();
        }
        else
        {
            InlineAiAnswerText = "";
            HasInlineAiDiffReview = false;
        }

        CancelInlineAiStream();
        var cts = new CancellationTokenSource();
        _inlineAiStreamCts = cts;
        IsInlineAiStreaming = true;

        var inlineSettings = Context.Settings?.Current.InlineAi;
        var request = new InlineAiRequest(
            Mode: mode,
            Prompt: prompt,
            FilePath: Location.Label,
            LanguageId: EditorLanguageId,
            Prefix: snapshot.Prefix,
            SelectedText: snapshot.SelectedText,
            Suffix: snapshot.Suffix,
            StartLine: snapshot.Range.StartLineNumber,
            EndLine: snapshot.Range.EndLineNumber,
            ProjectPath: ProjectRoot,
            PreferredProviderId: inlineSettings?.ProviderId,
            PreferredModelId: inlineSettings?.ModelId);

        var rawBuffer = new StringBuilder(512);
        try
        {
            await foreach (var chunk in client.StreamAsync(request, cts.Token))
            {
                if (Disposed || cts.IsCancellationRequested) break;
                if (string.IsNullOrEmpty(chunk.TextDelta)) continue;

                rawBuffer.Append(chunk.TextDelta);
                if (mode == InlineAiMode.Edit)
                {
                    InlineAiProposedText = InlineAiResponseParser.StripCodeFences(rawBuffer.ToString());
                    InlineAiDiffUpdated?.Invoke();
                }
                else
                {
                    InlineAiAnswerText = rawBuffer.ToString();
                }
            }

            if (!Disposed && !cts.IsCancellationRequested && mode == InlineAiMode.Edit)
            {
                InlineAiProposedText = InlineAiResponseParser.StripCodeFences(rawBuffer.ToString());
                _inlineAiHasCompletedEdit = true;
                VerifySnapshotStillCurrent();
                InlineAiDiffUpdated?.Invoke();
                OnPropertyChanged(nameof(CanAcceptInlineAi));
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (InlineAiUnavailableException)
        {
            HasInlineAiProvider = false;
            IsInlineAiProviderChecked = true;
            InlineAiProviderLabel = "";
            HasInlineAiDiffReview = false;
        }
        catch (Exception ex) when (ex is InlineAiException or HttpRequestException or IOException or InvalidOperationException)
        {
            InlineAiError = ex.Message;
            if (mode == InlineAiMode.Edit && rawBuffer.Length == 0)
            {
                HasInlineAiDiffReview = false;
            }
        }
        finally
        {
            if (ReferenceEquals(_inlineAiStreamCts, cts))
            {
                _inlineAiStreamCts = null;
                cts.Dispose();
            }
            IsInlineAiStreaming = false;
            OnPropertyChanged(nameof(CanAcceptInlineAi));
        }
    }

    [RelayCommand]
    private void AcceptInlineAi()
    {
        if (!CanAcceptInlineAi || _inlineAiSnapshot is not { } snapshot) return;

        if (!VerifySnapshotStillCurrent())
        {
            return;
        }

        if (ApplyEditorEdit is not { } applyEdit) return;

        var applied = false;
        _applyingInlineAiEdit = true;
        try
        {
            applied = applyEdit(snapshot.Range, InlineAiProposedText);
        }
        finally
        {
            _applyingInlineAiEdit = false;
        }

        if (applied)
        {
            DiscardInlineAi();
        }
    }

    internal async Task RefreshInlineAiProviderAsync()
    {
        CancelProviderLookup();
        var client = GetInlineAiClient();
        if (client is null)
        {
            HasInlineAiProvider = false;
            InlineAiProviderLabel = "";
            IsInlineAiProviderChecked = true;
            return;
        }

        var cts = new CancellationTokenSource();
        _inlineAiProviderCts = cts;
        try
        {
            var inlineSettings = Context.Settings?.Current.InlineAi;
            var backend = await client.ResolveBackendAsync(
                inlineSettings?.ProviderId,
                inlineSettings?.ModelId,
                cts.Token);
            if (Disposed || cts.IsCancellationRequested) return;

            if (backend is not null)
            {
                InlineAiProviderLabel = backend.DisplayLabel;
                HasInlineAiProvider = true;
            }
            else
            {
                InlineAiProviderLabel = "";
                HasInlineAiProvider = false;
            }
            IsInlineAiProviderChecked = true;
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception)
        {
            if (!Disposed && !cts.IsCancellationRequested)
            {
                InlineAiProviderLabel = "";
                HasInlineAiProvider = false;
                IsInlineAiProviderChecked = true;
            }
        }
        finally
        {
            if (ReferenceEquals(_inlineAiProviderCts, cts))
            {
                _inlineAiProviderCts = null;
                cts.Dispose();
            }
        }
    }

    private IInlineAiClient? GetInlineAiClient() =>
        ResolveInlineAiClient?.Invoke()
        ?? AppHost.Services.GetService(typeof(IInlineAiClient)) as IInlineAiClient;

    private void OnDocumentModifiedForInlineAi()
    {
        _documentRevision++;
        if (_applyingInlineAiEdit || _inlineAiSnapshot is null) return;
        if (!IsInlineAiOpen || (!IsInlineAiStreaming && !HasInlineAiDiffReview)) return;

        VerifySnapshotStillCurrent();
    }

    private bool VerifySnapshotStillCurrent()
    {
        if (_inlineAiSnapshot is not { } snapshot) return false;

        var liveText = ReadEditor?.Invoke();
        var changed = _documentRevision != snapshot.DocumentRevision
            || (liveText is not null && !string.Equals(liveText, snapshot.DocumentText, StringComparison.Ordinal));
        if (changed)
        {
            IsInlineAiDocumentStale = true;
            InlineAiError = AppLangResources.Get(AppLangResourceKind.InlineAiDocumentStaleWarning);
            return false;
        }
        return true;
    }

    private void CancelProviderLookup()
    {
        if (_inlineAiProviderCts is { } cts)
        {
            _inlineAiProviderCts = null;
            cts.Cancel();
            cts.Dispose();
        }
    }

    internal void OpenInlineAiDiffPreview(string proposedCode)
    {
        if (!ShowCodeEditor || !IsEditing || string.IsNullOrEmpty(proposedCode)) return;
        ClearInlineCompletion();
        CancelInlineAiStream();
        IsGoToLineOpen = false;
        var fullText = ReadEditor?.Invoke() ?? Text;
        var selection = ReadSelection?.Invoke();
        var snapshot = InlineAiContextBuilder.Capture(fullText, selection, _documentRevision);
        _inlineAiSnapshot = snapshot;
        InlineAiMode = InlineAiMode.Edit;
        InlineAiOriginalText = snapshot.SelectedText;
        InlineAiProposedText = proposedCode;
        _inlineAiHasCompletedEdit = true;
        IsInlineAiDocumentStale = false;
        InlineAiError = "";
        HasInlineAiDiffReview = true;
        IsInlineAiOpen = true;
        InlineAiDiffUpdated?.Invoke();
    }

    private void DisposeInlineAi()
    {
        CancelInlineAiStream();
        CancelProviderLookup();
        DisposeInlineCompletion();
        DisposeEditorChat();
    }
}
