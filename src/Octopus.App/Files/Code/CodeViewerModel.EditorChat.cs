using System.Collections.ObjectModel;
using System.Text;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Octopus.Agents.Providers;
using Octopus.App.AgentGui;
using Octopus.App.Localization;
using TKCode.Arc.Editor;

namespace Octopus.App.Files.Code;

/// <summary>One message bubble in the in-editor current-file AI chat drawer (Issue #73 P2).</summary>
public sealed partial class EditorAiChatMessage : ObservableObject
{
    public EditorAiChatMessage(bool isUser, string text)
    {
        IsUser = isUser;
        Text = text;
    }

    public bool IsUser { get; }
    public bool IsAssistant => !IsUser;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ExtractedCode), nameof(HasCodeBlock))]
    public partial string Text { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanApplyCode))]
    public partial bool IsStreaming { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CopyLabel))]
    public partial bool IsCopied { get; set; }

    public string? ExtractedCode => IsAssistant ? InlineAiResponseParser.ExtractFirstCodeBlock(Text) : null;
    public bool HasCodeBlock => !string.IsNullOrWhiteSpace(ExtractedCode);
    public bool CanApplyCode => HasCodeBlock && !IsStreaming;

    public string CopyLabel => IsCopied
        ? AppLangResources.Get(AppLangResourceKind.InlineAiCopied)
        : AppLangResources.Get(AppLangResourceKind.InlineAiCopy);
}

public sealed partial class CodeViewerModel
{
    private CancellationTokenSource? _editorChatCts;

    public ObservableCollection<EditorAiChatMessage> EditorChatMessages { get; } = [];

    [ObservableProperty] public partial bool IsEditorChatOpen { get; set; }
    [ObservableProperty] public partial string EditorChatInput { get; set; } = "";
    [ObservableProperty] public partial bool IncludeEditorChatFileContext { get; set; } = true;
    [ObservableProperty] public partial bool IsEditorChatStreaming { get; private set; }
    [ObservableProperty] public partial string EditorChatError { get; private set; } = "";
    [ObservableProperty] public partial string EditorChatContextSummary { get; private set; } = "";

    public event Action? EditorChatOpened;
    public event Action? EditorChatMessageAppended;

    public bool ShowEditorChatButton => ShowCodeEditor && HasContent;
    public bool HasEditorChatMessages => EditorChatMessages.Count > 0;
    public bool ShowEditorChatEmptyState => !HasEditorChatMessages && !IsEditorChatStreaming;
    public bool HasEditorChatError => !string.IsNullOrEmpty(EditorChatError);
    public bool ShowEditorChatNoProviderHint => IsEditorChatOpen && IsInlineAiProviderChecked && !HasInlineAiProvider;
    public bool CanSubmitEditorChat => IsEditorChatOpen && !IsEditorChatStreaming && HasInlineAiProvider && !string.IsNullOrWhiteSpace(EditorChatInput);
    public bool CanApplyEditorChatCode => ShowCodeEditor && IsEditing;

    internal string EditorChatSendShortcutMode => ComposerSendShortcut.ResolveMode(Context.Settings);

    public string EditorChatInputPlaceholder =>
        ComposerSendShortcut.SendKeyDisplay(EditorChatSendShortcutMode) is var key
            ? AppLangResources.Format(AppLangResourceKind.EditorChatInputPlaceholder, key)
            : AppLangResources.Format(AppLangResourceKind.EditorChatInputPlaceholder, "Enter");

    public string EditorChatStarterExplain => AppLangResources.Get(AppLangResourceKind.EditorChatStarterExplain);
    public string EditorChatStarterBugs => AppLangResources.Get(AppLangResourceKind.EditorChatStarterBugs);
    public string EditorChatStarterRefactor => AppLangResources.Get(AppLangResourceKind.EditorChatStarterRefactor);

    partial void OnIsEditorChatOpenChanged(bool value)
    {
        OnPropertyChanged(nameof(ShowEditorChatNoProviderHint));
        OnPropertyChanged(nameof(CanSubmitEditorChat));
        if (value)
        {
            RefreshEditorChatContextSummary();
            _ = RefreshInlineAiProviderAsync();
            EditorChatOpened?.Invoke();
        }
    }

    partial void OnEditorChatInputChanged(string value) =>
        OnPropertyChanged(nameof(CanSubmitEditorChat));

    partial void OnIsEditorChatStreamingChanged(bool value)
    {
        OnPropertyChanged(nameof(ShowEditorChatEmptyState));
        OnPropertyChanged(nameof(CanSubmitEditorChat));
    }

    partial void OnEditorChatErrorChanged(string value) =>
        OnPropertyChanged(nameof(HasEditorChatError));

    public void RefreshEditorChatContextSummary()
    {
        if (ReadSelection?.Invoke() is not { } sel)
        {
            EditorChatContextSummary = Location.Label;
            return;
        }

        var range = sel.Range;
        var hasSelection = range.StartLineNumber != range.EndLineNumber || range.StartColumn != range.EndColumn;
        EditorChatContextSummary = hasSelection
            ? $"{Location.Label} · L{range.StartLineNumber}–{range.EndLineNumber}"
            : $"{Location.Label} · L{sel.PositionLineNumber}";
    }

    [RelayCommand]
    private void ToggleEditorChat()
    {
        if (!ShowEditorChatButton) return;
        IsEditorChatOpen = !IsEditorChatOpen;
    }

    [RelayCommand]
    private void OpenEditorChat()
    {
        if (!ShowEditorChatButton) return;
        IsEditorChatOpen = true;
    }

    [RelayCommand]
    private void CloseEditorChat()
    {
        IsEditorChatOpen = false;
    }

    [RelayCommand]
    private void CancelEditorChatStream()
    {
        if (_editorChatCts is { } cts)
        {
            _editorChatCts = null;
            cts.Cancel();
            cts.Dispose();
        }
        IsEditorChatStreaming = false;
        foreach (var msg in EditorChatMessages)
        {
            if (msg.IsStreaming) msg.IsStreaming = false;
        }
    }

    [RelayCommand]
    private void ClearEditorChat()
    {
        CancelEditorChatStream();
        EditorChatMessages.Clear();
        EditorChatError = "";
        OnPropertyChanged(nameof(HasEditorChatMessages));
        OnPropertyChanged(nameof(ShowEditorChatEmptyState));
    }

    [RelayCommand]
    private Task UseEditorChatStarterAsync(string? starterPrompt)
    {
        if (string.IsNullOrWhiteSpace(starterPrompt)) return Task.CompletedTask;
        EditorChatInput = starterPrompt;
        return SendEditorChatAsync();
    }

    [RelayCommand]
    private void PromoteInlineAiAskToChat()
    {
        if (!ShowEditorChatButton) return;
        var prompt = InlineAiPrompt.Trim();
        var answer = InlineAiAnswerText.Trim();
        if (prompt.Length > 0)
        {
            EditorChatMessages.Add(new EditorAiChatMessage(isUser: true, prompt));
        }
        if (answer.Length > 0)
        {
            EditorChatMessages.Add(new EditorAiChatMessage(isUser: false, answer));
        }
        OnPropertyChanged(nameof(HasEditorChatMessages));
        OnPropertyChanged(nameof(ShowEditorChatEmptyState));
        DiscardInlineAiCommand.Execute(null);
        IsEditorChatOpen = true;
        EditorChatMessageAppended?.Invoke();
    }

    [RelayCommand]
    private async Task CopyEditorChatMessageAsync(EditorAiChatMessage? message)
    {
        if (message is null || string.IsNullOrEmpty(message.Text) || CopyTextAsync is null) return;
        await CopyTextAsync(message.ExtractedCode ?? message.Text);
        message.IsCopied = true;
    }

    [RelayCommand]
    private void ApplyEditorChatCodeAsDiff(EditorAiChatMessage? message)
    {
        if (message?.ExtractedCode is not { Length: > 0 } code || !ShowCodeEditor || !IsEditing)
        {
            return;
        }
        OpenInlineAiDiffPreview(code);
    }

    [RelayCommand]
    private void InsertEditorChatCodeAtCursor(EditorAiChatMessage? message)
    {
        if (message?.ExtractedCode is not { Length: > 0 } code || !ShowCodeEditor || !IsEditing || ApplyEditorEdit is null)
        {
            return;
        }

        var sel = ReadSelection?.Invoke();
        var range = sel?.Range ?? new TextRange(1, 1, 1, 1);
        _applyingInlineAiEdit = true;
        try
        {
            ApplyEditorEdit(range, code);
        }
        finally
        {
            _applyingInlineAiEdit = false;
        }
    }

    [RelayCommand]
    private async Task SendEditorChatAsync()
    {
        if (!ShowEditorChatButton || IsEditorChatStreaming) return;
        var prompt = EditorChatInput.Trim();
        if (prompt.Length == 0) return;

        var client = GetInlineAiClient();
        if (client is null)
        {
            HasInlineAiProvider = false;
            IsInlineAiProviderChecked = true;
            OnPropertyChanged(nameof(ShowEditorChatNoProviderHint));
            return;
        }

        if (!IsInlineAiProviderChecked || !HasInlineAiProvider)
        {
            await RefreshInlineAiProviderAsync();
            OnPropertyChanged(nameof(ShowEditorChatNoProviderHint));
            if (!HasInlineAiProvider) return;
        }

        // Snapshot prior turns before adding the new user & assistant messages.
        var history = EditorChatMessages
            .Where(m => !string.IsNullOrWhiteSpace(m.Text))
            .Select(m => new InlineAiChatTurn(m.IsUser ? "user" : "assistant", m.Text))
            .ToList();

        EditorChatInput = "";
        EditorChatError = "";
        EditorChatMessages.Add(new EditorAiChatMessage(isUser: true, prompt));
        var assistantMessage = new EditorAiChatMessage(isUser: false, "") { IsStreaming = true };
        EditorChatMessages.Add(assistantMessage);
        OnPropertyChanged(nameof(HasEditorChatMessages));
        OnPropertyChanged(nameof(ShowEditorChatEmptyState));
        EditorChatMessageAppended?.Invoke();

        CancelEditorChatStream();
        assistantMessage.IsStreaming = true;
        var cts = new CancellationTokenSource();
        _editorChatCts = cts;
        IsEditorChatStreaming = true;

        var fullText = ReadEditor?.Invoke() ?? Text;
        var selection = ReadSelection?.Invoke();
        var snapshot = InlineAiContextBuilder.Capture(fullText, selection, _documentRevision);
        RefreshEditorChatContextSummary();

        var inlineSettings = Context.Settings?.Current.InlineAi;
        var request = new InlineAiChatRequest(
            History: history,
            UserMessage: prompt,
            FilePath: Location.Label,
            LanguageId: EditorLanguageId,
            DocumentText: fullText,
            SelectedText: snapshot.SelectedText,
            CursorLine: selection?.PositionLineNumber ?? snapshot.Range.StartLineNumber,
            SelectionStartLine: snapshot.Range.StartLineNumber,
            SelectionEndLine: snapshot.Range.EndLineNumber,
            IncludeFileContext: IncludeEditorChatFileContext,
            ProjectPath: ProjectRoot,
            PreferredProviderId: inlineSettings?.ProviderId,
            PreferredModelId: inlineSettings?.ModelId);

        var buffer = new StringBuilder(512);
        try
        {
            await foreach (var chunk in client.StreamChatAsync(request, cts.Token))
            {
                if (cts.IsCancellationRequested || Disposed) break;
                if (chunk.TextDelta.Length == 0) continue;
                buffer.Append(chunk.TextDelta);
                assistantMessage.Text = buffer.ToString();
                EditorChatMessageAppended?.Invoke();
            }
        }
        catch (OperationCanceledException)
        {
            if (assistantMessage.Text.Length == 0)
            {
                EditorChatMessages.Remove(assistantMessage);
            }
        }
        catch (InlineAiUnavailableException)
        {
            HasInlineAiProvider = false;
            IsInlineAiProviderChecked = true;
            EditorChatMessages.Remove(assistantMessage);
            OnPropertyChanged(nameof(ShowEditorChatNoProviderHint));
        }
        catch (InlineAiException ex)
        {
            EditorChatError = ex.Message;
            if (assistantMessage.Text.Length == 0)
            {
                EditorChatMessages.Remove(assistantMessage);
            }
        }
        catch (Exception ex)
        {
            EditorChatError = ex.Message;
            if (assistantMessage.Text.Length == 0)
            {
                EditorChatMessages.Remove(assistantMessage);
            }
        }
        finally
        {
            assistantMessage.IsStreaming = false;
            if (ReferenceEquals(_editorChatCts, cts))
            {
                _editorChatCts = null;
                IsEditorChatStreaming = false;
            }
            cts.Dispose();
            OnPropertyChanged(nameof(HasEditorChatMessages));
            OnPropertyChanged(nameof(ShowEditorChatEmptyState));
        }
    }

    private void OnProviderStateChangedForEditorChat()
    {
        OnPropertyChanged(nameof(ShowEditorChatNoProviderHint));
        OnPropertyChanged(nameof(CanSubmitEditorChat));
    }

    private void OnSettingsChangedForEditorChat()
    {
        OnPropertyChanged(nameof(EditorChatInputPlaceholder));
        OnPropertyChanged(nameof(CanApplyEditorChatCode));
        OnPropertyChanged(nameof(ShowEditorChatButton));
    }

    private void DisposeEditorChat()
    {
        CancelEditorChatStream();
        EditorChatMessages.Clear();
    }
}
