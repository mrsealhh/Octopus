using System.Text.Json;
using System.Text.Json.Nodes;
using Octopus.Acp.Protocol;
using Octopus.Acp.Transport;

namespace Octopus.Acp.Dialects;

/// <summary>Result of a dialect handling a custom agent→client request (either interactive question or immediate settlement).</summary>
public sealed class AcpDialectRequestHandling
{
    /// <summary>Immediate reply to send back without prompting the user (e.g. <c>cursor/create_plan</c>, <c>craft/drainMidTurnQueue</c>).</summary>
    public JsonNode? ImmediateReply { get; init; }
    /// <summary>Optional markdown plan emitted alongside an immediate settlement.</summary>
    public string? PlanMarkdown { get; init; }
    /// <summary>Optional structured plan/todo entries emitted alongside an immediate settlement (e.g. <c>cursor/update_todos</c>).</summary>
    public IReadOnlyList<AcpPlanEntry>? PlanEntries { get; init; }
    /// <summary>When true, clears the active plan/workflow task list alongside an immediate settlement.</summary>
    public bool ClearPlan { get; init; }
    /// <summary>Optional normalized tool call update emitted alongside an immediate settlement (e.g. <c>cursor/generate_image</c>, <c>cursor/task</c>).</summary>
    public AcpToolCallUpdate? ToolCallUpdate { get; init; }
    /// <summary>Interactive question card shown to the user (never auto-approved even in full-access mode).</summary>
    public AcpQuestionRequest? Question { get; init; }
    /// <summary>Builds the JSON-RPC response payload from the user's selected answers (null means cancelled).</summary>
    public Func<IReadOnlyDictionary<string, IReadOnlyList<string>>?, JsonNode>? BuildQuestionReply { get; init; }
    /// <summary>Marks a <c>session/request_permission</c> call as user-required (never auto-approved in full mode).</summary>
    public bool RequireManualApproval { get; init; }
    /// <summary>Marks a <c>session/request_permission</c> call as an interactive Plan Approval gate (e.g. Claude Code <c>ExitPlanMode</c>).</summary>
    public bool IsPlanApproval { get; init; }
    /// <summary>Optional security warning or action summary to surface on the approval card.</summary>
    public string? ApprovalNotice { get; init; }
}

public sealed record AcpNonJsonLineHandling(bool RedactFromDiagnostics, string? DiagnosticReplacement, string? FatalErrorMessage);

/// <summary>How an agent spells inline skill tokens and where its local <c>SKILL.md</c> roots live.</summary>
public sealed record AcpSkillProfile(char SkillPrefix, IReadOnlyList<string> LocalSkillRoots);

/// <summary>Dialect-specific JSON-RPC request used to pull follow-up prompt suggestions after a completed turn.</summary>
public sealed record AcpPromptSuggestionPullRequest(string Method, JsonObject Params, TimeSpan? Timeout = null);

/// <summary>Deduplicated notice candidate extracted from a <c>session_info_update</c> metadata patch.</summary>
public sealed record AcpSessionInfoNoticeCandidate(string Key, string? Fingerprint, AcpSessionNotice? Notice);

/// <summary>
/// Per-agent ACP compatibility adapter modeled directly on Orca's <c>src/main/acp/acp-dialects/acp-dialect.ts</c>.
/// Keeps protocol core and GUI completely free of per-agent conditionals.
/// </summary>
public interface IAcpDialect
{
    string Id { get; }

    /// <summary>Whether to advertise <c>elicitation.form</c> during <c>initialize</c>.</summary>
    bool AdvertiseFormElicitation => false;

    /// <summary>Extra capability metadata to send during <c>initialize</c>.</summary>
    IReadOnlyDictionary<string, JsonNode>? ExtraClientCapabilitiesMeta => null;

    /// <summary>Whether to advertise prompt suggestions in the client session capabilities.</summary>
    bool AdvertisePromptSuggestions => false;

    /// <summary>Whether to advertise <c>session.notices</c> in v2 client capabilities so structured notices are emitted.</summary>
    bool AdvertiseSessionNotices => false;

    /// <summary>Whether this dialect supports native follow-up prompt suggestions (standard ACP, AIR metadata, custom notification, or post-turn RPC).</summary>
    bool SupportsPromptSuggestions => AdvertisePromptSuggestions;

    /// <summary>Whether the agent uses the v2 draft <c>info</c> and <c>capabilities</c> fields.</summary>
    bool UsesV2InitializeSchema => false;

    /// <summary>Optional clientInfo override when a dialect requires a custom ACP client descriptor.</summary>
    AcpImplementation? OverrideClientInfo(string? agentVersion) => null;

    /// <summary>Whether <c>@file</c> mentions must be emitted as <c>resource_link</c> prompt blocks.</summary>
    bool LinksFileMentions => false;

    /// <summary>Whether the agent advertises image support yet drops inline image blocks (pass file paths instead).</summary>
    bool DropsPromptImages => false;

    /// <summary>Allows unprompted background task/subagent notifications after <c>end_turn</c>.</summary>
    bool ReactiveWakeups => false;

    /// <summary>Slash commands to hide from the GUI because they would corrupt session state (e.g. <c>clear</c>, <c>reset</c>, <c>logout</c>).</summary>
    IReadOnlyCollection<string> WithheldCommands => [];

    /// <summary>Replacement slash command for <c>/compact</c> (e.g. <c>/compress</c> for Qwen/Hermes).</summary>
    string? CompactCommand => null;

    /// <summary>Config option id controlling fast mode (e.g. <c>fast</c> on Cursor).</summary>
    string? FastConfigId => null;

    /// <summary>Config option id controlling thinking toggle (e.g. <c>thinking</c> on Cursor).</summary>
    string? ThinkingConfigId => null;

    /// <summary>Maps CLI model aliases to ACP server model ids (e.g. Cursor <c>auto → default</c>).</summary>
    IReadOnlyDictionary<string, string>? ChatModelIdAliases => null;

    /// <summary>
    /// Maps a caller-supplied model identifier (e.g. <c>octopus/gpt-5</c> or <c>MiniMax-M2.7</c>) to the exact
    /// option value expected by the ACP server's model <c>configOption</c> (e.g. MiniMax Code's
    /// <c>m:&lt;provider&gt;:&lt;model&gt;:u</c> encoding). Return null to keep the original value.
    /// </summary>
    string? ResolveModelConfigValue(string requestedModelId, IReadOnlyList<AcpConfigSelectOption> advertisedOptions) => null;

    /// <summary>Maps CLI effort spellings to ACP server effort ids (e.g. Cursor <c>xhigh → extra-high</c>).</summary>
    IReadOnlyDictionary<string, string>? ChatEffortIdAliases => null;

    /// <summary>Maps Build/Plan interaction modes to native ACP mode ids.</summary>
    IReadOnlyDictionary<string, string>? InteractionModes => null;

    /// <summary>Selects a non-interactive auth method when <c>session/new</c> returns -32000 AuthRequired.</summary>
    string? SelectAuthMethod(IReadOnlyList<AcpAuthMethod> advertised, IReadOnlyDictionary<string, string> env) => null;

    /// <summary>Normalizes agent-specific <c>tool_call</c> / <c>tool_call_update</c> fields into unified Command/Stdout/Stderr/ExitCode/Diff.</summary>
    void NormalizeToolUpdate(AcpToolCallUpdate update) { }

    /// <summary>Inline skill token spelling and local discovery roots; null when the agent has no skill surface.</summary>
    AcpSkillProfile? SkillProfile => null;

    /// <summary>Classifies whether an advertised slash command is actually a skill and cleans its description.</summary>
    string? ExtractSkillDescription(AcpAvailableCommand command) => null;

    /// <summary>Intercepts agent-specific custom requests or special <c>session/request_permission</c> questions/warnings.</summary>
    AcpDialectRequestHandling? TryHandleRequest(string method, JsonElement? parameters, string requestId) => null;

    /// <summary>Translates a non-standard / extension notification outside <c>session/update</c> into a runtime event.</summary>
    AcpRuntimeEvent? TryTranslateNotification(string method, JsonElement? parameters) => null;

    /// <summary>Classifies agent-specific non-JSON stdout lines for redaction or fatal startup errors.</summary>
    AcpNonJsonLineHandling? ClassifyNonJsonStdoutLine(string line) => null;

    /// <summary>Retry session creation without MCP servers the agent reports as failed instead of failing the whole session.</summary>
    bool DropFailedMcpServersOnStartup => false;

    /// <summary>Detects whether an RPC error means authentication is required.</summary>
    bool IsAuthenticationRequired(AcpRpcException error) => error.Code == -32000;

    /// <summary>Extracts a clean user-facing error detail from a prompt error when available.</summary>
    string? FormatPromptError(AcpRpcException error) => null;

    /// <summary>
    /// Extracts user-facing notices/errors carried inside <c>session_info_update._meta</c>
    /// (for example Codex <c>_meta.codex.error</c> retries or <c>_meta.codex.threadStatus=systemError</c>).
    /// Each entry carries a slot <c>Key</c> and a <c>Fingerprint</c> so merged metadata snapshots do not re-emit
    /// unchanged entries; returning <c>Notice = null</c> clears the slot when a transient state recovers.
    /// </summary>
    IReadOnlyList<AcpSessionInfoNoticeCandidate> ExtractSessionInfoNotices(AcpSessionInfoUpdate info) => [];

    /// <summary>
    /// True when switching to a custom model id not listed by the ACP server requires reconnecting/resuming the
    /// session with updated launch environment preferences (e.g. <c>codex-acp</c>'s <c>CODEX_CONFIG</c>).
    /// </summary>
    bool ReconnectOnCustomModelSwitch => false;

    /// <summary>
    /// Applies initial launch preferences (such as a custom third-party model id or reasoning effort) to the
    /// ACP child process environment before startup.
    /// </summary>
    void ApplyLaunchPreferences(IDictionary<string, string> env, string? modelId, string? effortId) { }

    /// <summary>
    /// Applies prompt-suggestion launch preferences to the ACP child process environment before startup
    /// (e.g. disabling adapter-side prompt generation when the user turned suggestions off).
    /// </summary>
    void ApplyPromptSuggestionPreference(IDictionary<string, string> env, bool enabled) { }

    /// <summary>
    /// Builds an optional dialect-specific JSON-RPC request to pull follow-up prompt suggestions after a completed
    /// <c>end_turn</c> (e.g. Grok's <c>_x.ai/suggestPrompt</c>). Return null for push-based dialects.
    /// </summary>
    AcpPromptSuggestionPullRequest? BuildPromptSuggestionPullRequest(string sessionId, long generation) => null;

    /// <summary>Parses the JSON-RPC response from <see cref="BuildPromptSuggestionPullRequest"/> into suggestion strings.</summary>
    bool TryParsePromptSuggestionPullResponse(JsonElement response, long expectedGeneration, out IReadOnlyList<string> suggestions)
    {
        suggestions = [];
        return false;
    }
}
