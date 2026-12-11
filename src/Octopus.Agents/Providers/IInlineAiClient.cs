using Octopus.Core.Agents;

namespace Octopus.Agents.Providers;

/// <summary>Interaction mode for the in-editor <c>Cmd/Ctrl+K</c> inline AI bar.</summary>
public enum InlineAiMode
{
    /// <summary>Generate a replacement code edit for the active selection/cursor, reviewed via DiffEditor.</summary>
    Edit,
    /// <summary>Stream a Markdown explanation/answer about the active code without modifying the file.</summary>
    Ask,
}

/// <summary>Resolved provider and model ready to serve an inline AI request.</summary>
public sealed record InlineAiResolvedBackend(
    string ProviderId,
    string ProviderName,
    ProviderProtocol Protocol,
    string ModelId,
    bool IsCoWork)
{
    /// <summary>Compact pill label displayed in the inline AI bar.</summary>
    public string DisplayLabel => string.IsNullOrWhiteSpace(ProviderName)
        ? ModelId
        : $"{ProviderName} · {ModelId}";
}

/// <summary>Editor context and user instruction sent to <see cref="IInlineAiClient"/>.</summary>
public sealed record InlineAiRequest(
    InlineAiMode Mode,
    string Prompt,
    string FilePath,
    string LanguageId,
    string Prefix,
    string SelectedText,
    string Suffix,
    int StartLine,
    int EndLine,
    string? ProjectPath = null,
    string? PreferredProviderId = null,
    string? PreferredModelId = null);

/// <summary>Cursor context sent to <see cref="IInlineAiClient.CompleteAsync"/> for Tab ghost-text completion (Issue #73 P1).</summary>
public sealed record InlineAiCompletionRequest(
    string FilePath,
    string LanguageId,
    string Prefix,
    string Suffix,
    int CursorLine,
    int CursorColumn,
    string? ProjectPath = null,
    string? PreferredProviderId = null,
    string? PreferredModelId = null,
    int CandidateIndex = 0,
    IReadOnlyList<string>? PreviousCandidates = null,
    int MaxTokens = 256);

/// <summary>One prior message in an in-editor current-file AI chat session (Issue #73 P2).</summary>
public sealed record InlineAiChatTurn(string Role, string Content);

/// <summary>Current-file context and multi-turn history sent to <see cref="IInlineAiClient.StreamChatAsync"/> (Issue #73 P2).</summary>
public sealed record InlineAiChatRequest(
    IReadOnlyList<InlineAiChatTurn> History,
    string UserMessage,
    string FilePath,
    string LanguageId,
    string DocumentText,
    string SelectedText,
    int CursorLine,
    int SelectionStartLine,
    int SelectionEndLine,
    bool IncludeFileContext = true,
    string? ProjectPath = null,
    string? PreferredProviderId = null,
    string? PreferredModelId = null);

/// <summary>Incremental text delta and optional usage metrics parsed from an SSE stream.</summary>
public sealed record InlineAiStreamChunk(
    string TextDelta,
    long? InputTokens = null,
    long? OutputTokens = null,
    long? TotalTokens = null);

/// <summary>Base exception for inline AI failures surfaced cleanly in the editor bar.</summary>
public class InlineAiException : Exception
{
    public InlineAiException(string message) : base(message) { }
    public InlineAiException(string message, Exception innerException) : base(message, innerException) { }
}

/// <summary>Thrown when no enabled API-key provider or bound CoWork backend is available.</summary>
public sealed class InlineAiUnavailableException : InlineAiException
{
    public InlineAiUnavailableException(string message) : base(message) { }
}

/// <summary>Thrown when <see cref="Octopus.Core.Usage.IUsageBudgetGuard"/> blocks an inline AI request.</summary>
public sealed class InlineAiBudgetBlockedException : InlineAiException
{
    public InlineAiBudgetBlockedException(string message) : base(message) { }
}

/// <summary>
/// NativeAOT-safe direct streaming LLM client for in-editor AI: <c>Cmd/Ctrl+K</c> inline edit/ask,
/// <c>Tab</c> ghost-text completions, and current-file AI chat (Issue #73).
/// </summary>
public interface IInlineAiClient
{
    /// <summary>
    /// Resolves the active backend (explicit settings override, first enabled API-key provider, or CoWork fallback),
    /// or returns null when no compatible backend is configured.
    /// </summary>
    Task<InlineAiResolvedBackend?> ResolveBackendAsync(
        string? preferredProviderId = null,
        string? preferredModelId = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Streams response chunks for <paramref name="request"/> after enforcing budget guard checks and reporting
    /// observed token usage back to the guard.
    /// </summary>
    IAsyncEnumerable<InlineAiStreamChunk> StreamAsync(
        InlineAiRequest request,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Requests a short fill-in-the-middle completion for the cursor position. Treated as a background request by
    /// <see cref="Octopus.Core.Usage.IUsageBudgetGuard"/> so budget policies can pause auto-completions independently.
    /// </summary>
    Task<string> CompleteAsync(
        InlineAiCompletionRequest request,
        CancellationToken cancellationToken = default) =>
        Task.FromResult("");

    /// <summary>
    /// Streams a multi-turn response grounded in the active editor file and selection.
    /// </summary>
    IAsyncEnumerable<InlineAiStreamChunk> StreamChatAsync(
        InlineAiChatRequest request,
        CancellationToken cancellationToken = default) =>
        EmptyStreamAsync();

    private static async IAsyncEnumerable<InlineAiStreamChunk> EmptyStreamAsync()
    {
        await Task.CompletedTask;
        yield break;
    }
}
