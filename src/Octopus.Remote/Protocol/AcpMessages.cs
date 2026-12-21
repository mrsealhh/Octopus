using System.Text.Json;
using System.Text.Json.Serialization;

namespace Octopus.Remote.Protocol;

// A host's agent that runs as an ACP conversation in a GUI tab, shown on a device (design/ui/移动端功能扩展方案.html, G-A).
// The host keeps the conversation (the agent's process, its permissions, its dialect); the device sees a flattened
// copy of the tab's timeline and sends prompts, answers and choices back. The computer and the device look at the
// same conversation: whatever is answered on one closes the card on the other.
//
// acp/attach    device → host  AcpRefMessage           → AcpSnapshotMessage (the latest entries and the sequence number)
// acp/detach    device → host  AcpRefMessage           → Nothing
// acp/prompt    device → host  AcpPromptMessage        → Nothing (queued by the tab when a turn runs)
// acp/cancel    device → host  AcpCancelMessage        → Nothing (unscoped Stop when collab fields are omitted)
// acp/respond   device → host  AcpRespondMessage       → Nothing (a permission or question card)
// acp/setOption device → host  AcpSetOptionMessage     → Nothing
// acp/mentionTargets device → host  AcpMentionTargetsRequestMessage → AcpMentionTargetsMessage (sessions and agents
//               the prompt may @-mention; only with the acp.mentions capability)
// acp/update    host → device  AcpUpdateMessage (event, for each attached item; Sequence grows by one per event)
//
// A device that sees a gap in Sequence (it was away) attaches again for a fresh snapshot.

/// <summary>Names one GUI conversation: the item's id.</summary>
public sealed class AcpRefMessage
{
    public string ItemId { get; set; } = "";
}

/// <summary>
/// Parameters for <see cref="RemoteMethods.AcpAttach"/>; wire-compatible with <see cref="AcpRefMessage"/>.
/// Optionally supplies a non-secret tunnel provider descriptor so restored remote GUI conversations re-inject the
/// controller's local provider after a host restart.
/// </summary>
public sealed class AcpAttachMessage
{
    public string ItemId { get; set; } = "";
    /// <summary>Optional non-secret tunnel provider descriptor when forwarding local controller API keys into this remote conversation.</summary>
    public LlmTunnelProviderMessage? TunnelProvider { get; set; }
    /// <summary>When true, requests the host to reconnect an errored/disconnected/auth-required ACP conversation before returning.</summary>
    public bool Reconnect { get; set; }
}

/// <summary>Reads entries before a stable timeline id; null starts at the newest entry.</summary>
public sealed class AcpHistoryRequestMessage
{
    public string ItemId { get; set; } = "";
    public string? BeforeId { get; set; }
    public int Limit { get; set; } = AcpLimits.SnapshotEntries;
}

/// <summary>One older page, oldest first. The cursor remains valid as newer turns arrive.</summary>
public sealed class AcpHistoryMessage
{
    public string ItemId { get; set; } = "";
    public List<AcpEntryMessage> Entries { get; set; } = [];
    public bool HasEarlier { get; set; }
}

/// <summary>
/// Stops a GUI conversation's active turn. When collaboration identity fields are omitted (or null), acts as an
/// unconditional Stop (wire-compatible with <see cref="AcpRefMessage"/>); when set on a host with
/// <see cref="RemoteMethods.CapabilityAcpCollabCancel"/>, cancels matching queued prompts or only a matching active turn.
/// </summary>
public sealed class AcpCancelMessage
{
    public string ItemId { get; set; } = "";
    public string? CollabThreadId { get; set; }
    public string? CollabTaskId { get; set; }
    public string? CollabDeliveryId { get; set; }
}

/// <summary>How a GUI conversation is doing, as a device shows it.</summary>
public static class AcpStates
{
    /// <summary>The agent's process is starting or the conversation is being loaded.</summary>
    public const string Connecting = "connecting";
    /// <summary>Waiting for the next prompt.</summary>
    public const string Ready = "ready";
    /// <summary>A turn runs.</summary>
    public const string Working = "working";
    /// <summary>A permission or question card waits for an answer.</summary>
    public const string Waiting = "waiting";
    /// <summary>The agent could not be started or the connection to it broke; <see cref="AcpSnapshotMessage.ErrorText"/> says why.</summary>
    public const string Error = "error";
}

/// <summary>What an entry of the timeline is.</summary>
public static class AcpEntryKinds
{
    /// <summary>What the person sent: <see cref="AcpEntryMessage.Text"/> and <see cref="AcpEntryMessage.Attachments"/>.</summary>
    public const string User = "user";
    /// <summary>One turn of the agent: thought, Markdown, tools and plan.</summary>
    public const string Assistant = "assistant";
    /// <summary>The agent asks to be allowed to do something: <see cref="AcpEntryMessage.Permission"/>.</summary>
    public const string Permission = "permission";
    /// <summary>The agent asks the person questions: <see cref="AcpEntryMessage.Question"/>.</summary>
    public const string Question = "question";
    /// <summary>Inline divider marking an in-session agent switch and context handoff boundary: <see cref="AcpEntryMessage.AgentSwitch"/>.</summary>
    public const string AgentSwitch = "agent_switch";
}

/// <summary>Wire schema version of remote ACP GUI snapshots and updates.</summary>
public static class AcpProtocolVersions
{
    /// <summary>v1: flattened single-slot assistant entry (<c>Text</c>, <c>Thought</c>, <c>Tools</c>, <c>Notes</c>, <c>Plan</c>).</summary>
    public const int V1 = 1;
    /// <summary>v2: chronological interleaved <see cref="AcpEntryMessage.Blocks"/> and incremental <see cref="AcpUpdateMessage.BlockDeltas"/>.</summary>
    public const int V2 = 2;
}

/// <summary>Block kinds carried in <see cref="AcpEntryMessage.Blocks"/> (ACP 2.0 Scheme A chronological stream).</summary>
public static class AcpBlockKinds
{
    public const string Thought = "thought";
    public const string Tool = "tool";
    public const string Plan = "plan";
    public const string Markdown = "markdown";
    public const string Image = "image";
    public const string Notice = "notice";
}

/// <summary>Subtypes of <see cref="AcpBlockKinds.Notice"/> blocks.</summary>
public static class AcpNoticeKinds
{
    public const string Compaction = "compaction";
    public const string StopReason = "stop_reason";
}

/// <summary>
/// Typed reasons an assistant turn stopped, carried beside the raw ACP <see cref="AcpEntryMessage.StopReason"/>.
/// Clients treat an unknown or absent kind conservatively; they never infer more than the host said.
/// </summary>
public static class AcpStopKinds
{
    /// <summary>The agent ended the turn on its own.</summary>
    public const string EndTurn = "end_turn";
    /// <summary>A person pressed Stop, or a collaborator cancelled this turn.</summary>
    public const string ManualStop = "manual_stop";
    /// <summary>The turn was cancelled and the host cannot say by whom.</summary>
    public const string Cancelled = "cancelled";
    /// <summary>The agent hit its token limit.</summary>
    public const string MaxTokens = "max_tokens";
    /// <summary>The agent hit its turn-request limit.</summary>
    public const string MaxTurnRequests = "max_turn_requests";
    /// <summary>The agent refused the prompt.</summary>
    public const string Refusal = "refusal";
    /// <summary>The turn failed; <see cref="AcpEntryMessage.ErrorText"/> says why.</summary>
    public const string Error = "error";
    /// <summary>The agent's process or connection ended mid-turn.</summary>
    public const string TransportLost = "transport_lost";
}

/// <summary>A conversation as it is when a device attaches.</summary>
public sealed class AcpSnapshotMessage
{
    public string ItemId { get; set; } = "";
    /// <summary>Negotiated remote ACP wire version (<see cref="AcpProtocolVersions.V1"/> or <see cref="AcpProtocolVersions.V2"/>; 0 on older hosts means v1).</summary>
    public int ProtocolVersion { get; set; } = AcpProtocolVersions.V1;
    /// <summary>The number of the last update included; the next <see cref="AcpUpdateMessage"/> has this plus one.</summary>
    public long Sequence { get; set; }
    /// <summary>One of <see cref="AcpStates"/>.</summary>
    public string State { get; set; } = AcpStates.Connecting;
    /// <summary>A line about what it is doing (starting the agent, installing an adapter…); null when nothing to say.</summary>
    public string? StatusDetail { get; set; }
    /// <summary>Why it failed, when <see cref="State"/> is <see cref="AcpStates.Error"/>.</summary>
    public string? ErrorText { get; set; }
    /// <summary>The active agent's catalog id (null on older hosts).</summary>
    public string? AgentId { get; set; }
    /// <summary>The agent's name, for the header.</summary>
    public string AgentName { get; set; } = "";
    /// <summary>Installed &amp; enabled ACP agents that this session can switch to on the host; null on older hosts.</summary>
    public List<AcpSwitchableAgentMessage>? SwitchableAgents { get; set; }
    /// <summary>Active pending context handoff banner text when staged for the next prompt; null/empty when none.</summary>
    public string? PendingHandoffBanner { get; set; }
    /// <summary>The latest entries in order, oldest first (at most <see cref="AcpLimits.SnapshotEntries"/>).</summary>
    public List<AcpEntryMessage> Entries { get; set; } = [];
    /// <summary>True when older entries were left out.</summary>
    public bool HasEarlier { get; set; }
    /// <summary>Prompts queued while a turn runs.</summary>
    public int QueuedCount { get; set; }
    /// <summary>Detailed prompts currently queued on the host (in dispatch order); null on older hosts that only send <see cref="QueuedCount"/>.</summary>
    public List<AcpQueuedPromptMessage>? QueuedPrompts { get; set; }
    public AcpComposerMessage Composer { get; set; } = new();
    /// <summary>Session-level workflow task list (<c>TodoWrite</c>, <c>TaskCreate</c>/<c>TaskUpdate</c>, <c>update_steps</c>, or ACP <c>plan</c>).</summary>
    public List<AcpWorkflowTaskMessage>? Tasks { get; set; }
    /// <summary>Spawned subagents tracked by this conversation on the host; null when empty or from an older host.</summary>
    public List<AcpSubagentMessage>? Subagents { get; set; }
    /// <summary>Live token/context/cost/speed telemetry snapshot; null on older hosts.</summary>
    public AcpTelemetryMessage? Telemetry { get; set; }
    /// <summary>True when the active ACP session supports forking into a new conversation.</summary>
    public bool CanFork { get; set; }
    /// <summary>True when the active ACP session supports listing/loading historical sessions.</summary>
    public bool CanListSessions { get; set; }
}

/// <summary>What changed since the last update. Entries are sent whole whenever anything in them changed.</summary>
public sealed class AcpUpdateMessage
{
    public string ItemId { get; set; } = "";
    public long Sequence { get; set; }
    /// <summary>New or changed entries; a new one goes after <see cref="AcpEntryMessage.AfterId"/> (null: at the end).</summary>
    public List<AcpEntryMessage> Upserts { get; set; } = [];
    /// <summary>
    /// ACP 2.0 incremental append deltas for streaming text/thought blocks (sent only to peers that negotiated
    /// <c>acp.v2</c>; avoids re-sending full 32 KB entries on every streaming tick).
    /// </summary>
    public List<AcpBlockDeltaMessage>? BlockDeltas { get; set; }
    /// <summary>
    /// In-process v1 fallback upserts paired with <see cref="BlockDeltas"/> so <c>HostConnection</c> can
    /// transparently downgrade delta-only v2 updates to full v1 <see cref="Upserts"/> for 1.x peers without
    /// serializing them to 2.0 peers.
    /// </summary>
    [JsonIgnore]
    public List<AcpEntryMessage>? LegacyFallbackUpserts { get; set; }
    /// <summary>Ids of entries that left the timeline.</summary>
    public List<string> Removed { get; set; } = [];
    /// <summary>Set when it changed; null when it did not.</summary>
    public string? State { get; set; }
    public string? StatusDetail { get; set; }
    public string? ErrorText { get; set; }
    /// <summary>Set when the session switched to another agent; null when unchanged.</summary>
    public string? AgentId { get; set; }
    /// <summary>Set when the session switched to another agent; null when unchanged.</summary>
    public string? AgentName { get; set; }
    /// <summary>Set when the list of switchable agents or their active/in-session flags changed; null when unchanged.</summary>
    public List<AcpSwitchableAgentMessage>? SwitchableAgents { get; set; }
    /// <summary>Set when the pending handoff banner changed (empty string means cleared; null means unchanged).</summary>
    public string? PendingHandoffBanner { get; set; }
    public int? QueuedCount { get; set; }
    /// <summary>Set when the queued prompt list changed (empty list means cleared; null means unchanged).</summary>
    public List<AcpQueuedPromptMessage>? QueuedPrompts { get; set; }
    /// <summary>Set when the choices or the chosen values changed.</summary>
    public AcpComposerMessage? Composer { get; set; }
    /// <summary>Set when the session-level task list changed (empty list means cleared; null means unchanged).</summary>
    public List<AcpWorkflowTaskMessage>? Tasks { get; set; }
    /// <summary>Set when the conversation's subagent list or status changed (empty list means cleared; null means unchanged).</summary>
    public List<AcpSubagentMessage>? Subagents { get; set; }
    /// <summary>Set when live session telemetry (tokens, TPS, context window, cost) changed; null when unchanged.</summary>
    public AcpTelemetryMessage? Telemetry { get; set; }
}

/// <summary>One entry of the timeline. Only the fields of its <see cref="Kind"/> are set.</summary>
public sealed class AcpEntryMessage
{
    /// <summary>Stable for the life of the entry on the host.</summary>
    public string Id { get; set; } = "";
    /// <summary>One of <see cref="AcpEntryKinds"/>.</summary>
    public string Kind { get; set; } = AcpEntryKinds.Assistant;
    /// <summary>In an update: the entry a new one goes after; null puts it at the end. Ignored for an entry the device has.</summary>
    public string? AfterId { get; set; }
    /// <summary>User: what was sent. Assistant: the answer as Markdown (cut to <see cref="AcpLimits.TextChars"/> from the start).</summary>
    public string? Text { get; set; }
    /// <summary>Assistant: what it thought (cut like <see cref="Text"/>).</summary>
    public string? Thought { get; set; }
    /// <summary>Assistant: still streaming.</summary>
    public bool IsStreaming { get; set; }
    /// <summary>Assistant: why the turn failed.</summary>
    public string? ErrorText { get; set; }
    /// <summary>Assistant: why the turn stopped when it did not end normally (for example, <c>cancelled</c>). Null on normal completion or older hosts.</summary>
    public string? StopReason { get; set; }
    /// <summary>
    /// Assistant: typed why the turn stopped (one of <see cref="AcpStopKinds"/>), so a mirror can tell a manual stop
    /// from an ordinary end or a lost agent. Null on older hosts, or when the host could not classify the reason.
    /// </summary>
    public string? StopKind { get; set; }
    /// <summary>Assistant: how long the turn took, as the host words it ("12s").</summary>
    public string? Duration { get; set; }
    /// <summary>User: the names of the attached files and images.</summary>
    public List<string>? Attachments { get; set; }
    /// <summary>Assistant: its tool calls in order.</summary>
    public List<AcpToolMessage>? Tools { get; set; }
    /// <summary>Assistant: intermediate text segments folded into the work area.</summary>
    public List<AcpWorkNoteMessage>? Notes { get; set; }
    /// <summary>Assistant: its plan, when it made one.</summary>
    public List<AcpPlanEntryMessage>? Plan { get; set; }
    /// <summary>
    /// ACP 2.0: chronological interleaved block stream (Scheme A) preserving exact relative order of thoughts,
    /// tool calls, plans, interleaved Markdown segments, inline images, and notices. Null on v1 hosts or when
    /// downgraded for v1 clients.
    /// </summary>
    public List<AcpBlockMessage>? Blocks { get; set; }
    /// <summary>Returns a shallow copy with a different block list, preserving the remaining entry metadata.</summary>
    public AcpEntryMessage WithBlocks(List<AcpBlockMessage>? blocks)
    {
        var copy = (AcpEntryMessage)MemberwiseClone();
        copy.Blocks = blocks;
        return copy;
    }
    public AcpPermissionMessage? Permission { get; set; }
    public AcpQuestionMessage? Question { get; set; }
    /// <summary>Assistant: the agent id that authored this turn (useful when a session spans multiple agents).</summary>
    public string? AgentId { get; set; }
    /// <summary>Assistant: the agent display name that authored this turn.</summary>
    public string? AgentName { get; set; }
    /// <summary>AgentSwitch: transition details for an inline agent-switch divider.</summary>
    public AcpAgentSwitchMessage? AgentSwitch { get; set; }
    /// <summary>Optional structured collaboration attribution preserved across display text or snapshot truncation; null for ordinary turns or older hosts.</summary>
    public AcpCollabCorrelationMessage? Collab { get; set; }
    /// <summary>Optional typed result of the delivery; null for ordinary turns, older hosts, or unconfirmed output.</summary>
    public AcpStructuredResultMessage? StructuredResult { get; set; }
}

/// <summary>
/// Optional typed result of a collaboration delivery, carried beside <see cref="AcpEntryMessage.Collab"/>.
/// It is the peer face of the local <c>structured_result</c> contract: references stay opaque, and an absent outcome
/// means the surface could not confirm one (for example unconfirmed PTY output) rather than success.
/// </summary>
public sealed class AcpStructuredResultMessage
{
    /// <summary><c>agreed</c>, <c>continue</c>, <c>blocked</c>, <c>needs_input</c>, or a report outcome such as <c>ambiguous_terminal_output</c>; null when unconfirmed.</summary>
    public string? Outcome { get; set; }
    /// <summary>A concise result summary; null when the surface only has display text.</summary>
    public string? Summary { get; set; }
    /// <summary>Opaque references (paths or URLs) as the delegate sent them; peers never open or resolve them.</summary>
    public List<string>? Artifacts { get; set; }
    /// <summary>Files the delegate said it changed, as sent; peers never open them.</summary>
    public List<string>? ModifiedFiles { get; set; }
    /// <summary>The delivery this result settles; must match <see cref="AcpCollabCorrelationMessage.DeliveryId"/> when both are present.</summary>
    public string? DeliveryId { get; set; }
    /// <summary>Typed why the reported attempt ended (see <c>CollabExitReasons</c> on the app side); null when unconfirmed.</summary>
    public string? ExitReason { get; set; }
}

/// <summary>Structured collaboration attribution carried alongside a timeline entry independently of display text.</summary>
public sealed class AcpCollabCorrelationMessage
{
    public string? ThreadId { get; set; }
    public string? TaskId { get; set; }
    public string? DeliveryId { get; set; }
    public bool ExpectsReply { get; set; }
    /// <summary>True when this turn ended normally while unfinished host-side child delegations owned by the turn remain active; omitted on older hosts or ordinary completions.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool Deferred { get; set; }
}

/// <summary>One chronological block inside an ACP 2.0 assistant entry (<see cref="AcpEntryMessage.Blocks"/>).</summary>
public sealed class AcpBlockMessage
{
    /// <summary>Stable per-entry block id used for in-place reconciliation and <see cref="AcpBlockDeltaMessage"/> appends.</summary>
    public string Id { get; set; } = "";
    /// <summary>One of <see cref="AcpBlockKinds"/> (unknown kinds are ignored gracefully by older/newer clients).</summary>
    public string Kind { get; set; } = AcpBlockKinds.Markdown;
    /// <summary>Markdown or thought text, or notice message.</summary>
    public string? Text { get; set; }
    /// <summary>For <see cref="AcpBlockKinds.Tool"/>: references <see cref="AcpToolMessage.Id"/> in <see cref="AcpEntryMessage.Tools"/>.</summary>
    public string? ToolId { get; set; }
    /// <summary>True while this block is still actively streaming on the host.</summary>
    public bool IsStreaming { get; set; }
    /// <summary>For <see cref="AcpBlockKinds.Image"/>: image generation/output metadata.</summary>
    public AcpImageMessage? Image { get; set; }
    /// <summary>For <see cref="AcpBlockKinds.Notice"/>: one of <see cref="AcpNoticeKinds"/>.</summary>
    public string? NoticeKind { get; set; }
}

/// <summary>Inline generated image metadata carried in an ACP 2.0 <see cref="AcpBlockKinds.Image"/> block.</summary>
public sealed class AcpImageMessage
{
    public string Id { get; set; } = "";
    /// <summary><c>queued</c>, <c>generating</c>, <c>done</c>, or <c>error</c>.</summary>
    public string Status { get; set; } = "done";
    public double? Progress { get; set; }
    public double AspectRatio { get; set; } = 1.0;
    public string? Prompt { get; set; }
    public string? AltText { get; set; }
    public string? FilePath { get; set; }
    /// <summary>
    /// An http(s) URL of an image a tool returned (a product photo, a payment QR code). The phone can load it itself
    /// and open it in the system browser, which a QR code needs because a phone cannot scan its own screen. Null on
    /// older hosts and for images that only exist as host files or bytes.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Uri { get; set; }
    public string? ErrorMessage { get; set; }
}

/// <summary>Incremental append delta for a single ACP 2.0 streaming block.</summary>
public sealed class AcpBlockDeltaMessage
{
    public string EntryId { get; set; } = "";
    public string BlockId { get; set; } = "";
    /// <summary>One of <see cref="AcpBlockKinds"/> (<see cref="AcpBlockKinds.Markdown"/> or <see cref="AcpBlockKinds.Thought"/>).</summary>
    public string Kind { get; set; } = AcpBlockKinds.Markdown;
    /// <summary>When creating a new block in an existing entry: the preceding block id (null appends to the end).</summary>
    public string? AfterBlockId { get; set; }
    /// <summary>Text suffix to append to the block.</summary>
    public string? AppendText { get; set; }
    /// <summary>Updated streaming flag of the block (null keeps current flag).</summary>
    public bool? IsStreaming { get; set; }
}

/// <summary>One intermediate assistant text segment folded into the work area.</summary>
public sealed class AcpWorkNoteMessage
{
    public string Text { get; set; } = "";
    /// <summary>Zero-based index in <see cref="AcpEntryMessage.Tools"/> before which this text appeared.</summary>
    public int BeforeToolIndex { get; set; }
}

/// <summary>One tool call of a turn.</summary>
public sealed class AcpToolMessage
{
    public string Id { get; set; } = "";
    public string Title { get; set; } = "";
    /// <summary>ACP's kind: <c>read</c>, <c>edit</c>, <c>delete</c>, <c>move</c>, <c>search</c>, <c>execute</c>, <c>think</c>, <c>fetch</c>, <c>other</c>.</summary>
    public string Kind { get; set; } = "other";
    /// <summary><c>pending</c>, <c>in_progress</c>, <c>completed</c> or <c>failed</c>.</summary>
    public string Status { get; set; } = "in_progress";
    /// <summary>The command line of an <c>execute</c> call.</summary>
    public string? Command { get; set; }
    /// <summary>The file it is mostly about.</summary>
    public string? Path { get; set; }
    public int Added { get; set; }
    public int Removed { get; set; }
    public int? ExitCode { get; set; }
    /// <summary>What it printed or returned, its last <see cref="AcpLimits.ToolOutputChars"/> characters.</summary>
    public string? Output { get; set; }
    /// <summary>The diff of an edit, one line each with its <c>+</c>, <c>-</c> or space first (at most <see cref="AcpLimits.DiffLines"/>).</summary>
    public List<string>? Diff { get; set; }
}

public sealed class AcpPlanEntryMessage
{
    public string Content { get; set; } = "";
    /// <summary><c>pending</c>, <c>in_progress</c> or <c>completed</c>.</summary>
    public string Status { get; set; } = "pending";
}

/// <summary>One task in the session-level workflow task list.</summary>
public sealed class AcpWorkflowTaskMessage
{
    public string Id { get; set; } = "";
    public string Title { get; set; } = "";
    /// <summary><c>pending</c>, <c>in_progress</c>, <c>completed</c> or <c>failed</c>.</summary>
    public string Status { get; set; } = "pending";
    /// <summary>Optional live gerund/progress text shown while <c>in_progress</c>.</summary>
    public string? ActiveForm { get; set; }
    /// <summary>Optional subagent owner name.</summary>
    public string? Owner { get; set; }
    /// <summary>Optional prerequisite task ids blocking this task.</summary>
    public List<string>? BlockedBy { get; set; }
}

/// <summary>One tool step executed inside a subagent, mirrored to remote ACP GUI tabs and right-panel Subagent inspector.</summary>
public sealed class AcpSubagentStepMessage
{
    public string Id { get; set; } = "";
    public string ToolName { get; set; } = "";
    public string Kind { get; set; } = "other";
    public string? Target { get; set; }
    /// <summary><c>in_progress</c>, <c>completed</c>, or <c>failed</c>.</summary>
    public string Status { get; set; } = "in_progress";
}

/// <summary>One spawned subagent tracked by a hosted ACP GUI conversation.</summary>
public sealed class AcpSubagentMessage
{
    public string Id { get; set; } = "";
    public string AgentType { get; set; } = "general-purpose";
    public string? Description { get; set; }
    public string? Prompt { get; set; }
    public string? Model { get; set; }
    public string? WorktreeIsolation { get; set; }
    public bool IsBackground { get; set; }
    /// <summary><c>running</c>, <c>done</c>, <c>failed</c>, or <c>interrupted</c>.</summary>
    public string Status { get; set; } = "running";
    public DateTimeOffset StartedAt { get; set; }
    public DateTimeOffset? EndedAt { get; set; }
    public string? LastAction { get; set; }
    public string? Summary { get; set; }
    public List<AcpSubagentStepMessage>? Steps { get; set; }
}

/// <summary>A permission card.</summary>
public sealed class AcpPermissionMessage
{
    public string Title { get; set; } = "";
    /// <summary>What exactly it wants to do (a command, a path).</summary>
    public string? Detail { get; set; }
    /// <summary>A warning the dialect attached (a dangerous command, a question it must not answer itself).</summary>
    public string? Warning { get; set; }
    public List<AcpOptionMessage> Options { get; set; } = [];
    public bool IsResolved { get; set; }
    /// <summary>What was chosen, once resolved ("Allowed once").</summary>
    public string? ResolvedSummary { get; set; }
}

/// <summary>A choice: a permission option, a model, a mode, an answer to a question.</summary>
public sealed class AcpOptionMessage
{
    public string Id { get; set; } = "";
    public string Label { get; set; } = "";
    /// <summary>Permission options: ACP's kind (<c>allow_once</c>, <c>allow_always</c>, <c>reject_once</c>, <c>reject_always</c>). Answers: a description.</summary>
    public string? Detail { get; set; }
    /// <summary>Optional metadata / provider group tag (e.g. model provider or config group).</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Meta { get; set; }
}

/// <summary>A question card: one or more questions, each with choices and maybe free text.</summary>
public sealed class AcpQuestionMessage
{
    public string Title { get; set; } = "";
    public List<AcpQuestionFieldMessage> Fields { get; set; } = [];
    public bool IsResolved { get; set; }
    public string? ResolvedSummary { get; set; }
}

public sealed class AcpQuestionFieldMessage
{
    public string Id { get; set; } = "";
    public string Prompt { get; set; } = "";
    public bool MultiSelect { get; set; }
    public bool AllowFreeText { get; set; }
    public List<AcpOptionMessage> Choices { get; set; } = [];
}

/// <summary>A custom ACP <c>session/configOptions</c> item mirrored to remote composers.</summary>
public sealed class AcpCustomOptionMessage
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Description { get; set; }
    public bool IsBoolean { get; set; }
    public bool BoolValue { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? SelectedValue { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<AcpOptionMessage>? Choices { get; set; }
}

/// <summary>One slash command or skill the agent offers above the input.</summary>
public sealed class AcpSlashCommandMessage
{
    public string Name { get; set; } = "";
    public string Description { get; set; } = "";
    public string? InputHint { get; set; }
    public bool IsSkill { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Prefix { get; set; }
}

/// <summary>What can be chosen above the input: model, mode, permissions, effort, toggles, custom options, and slash commands, each with the current value.</summary>
public sealed class AcpComposerMessage
{
    public List<AcpOptionMessage> Models { get; set; } = [];
    public string? Model { get; set; }
    public List<AcpOptionMessage> Modes { get; set; } = [];
    public string? Mode { get; set; }
    public List<AcpOptionMessage> Efforts { get; set; } = [];
    public string? Effort { get; set; }
    /// <summary>Dedicated permission levels when the agent exposes permissions independently of (or alongside) modes; null on older hosts.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<AcpOptionMessage>? Permissions { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Permission { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? ShowFastToggle { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? FastMode { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? ShowThinkingToggle { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? ThinkingEnabled { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<AcpCustomOptionMessage>? CustomOptions { get; set; }
    /// <summary>Slash commands and skills the agent currently offers; null when empty or from an older host.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<AcpSlashCommandMessage>? Commands { get; set; }
    /// <summary>Inline follow-up prompt suggestion currently offered by the agent; null when none or from an older host.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? PromptSuggestion { get; set; }
}

public sealed class AcpPromptMessage
{
    public string ItemId { get; set; } = "";
    public string Text { get; set; } = "";
    /// <summary>Paths inside the item's project (or uploaded for the session via <c>fs/upload</c>) to attach.</summary>
    public List<string>? Attachments { get; set; }
    /// <summary>
    /// Sessions and agents @-mentioned inline in <see cref="Text"/>, in order of appearance; each one's
    /// <see cref="AcpMentionMessage.Text"/> appears verbatim in the text. Sent only to hosts with the acp.mentions capability.
    /// </summary>
    public List<AcpMentionMessage>? Mentions { get; set; }
    /// <summary>When true and a turn is active, interrupts the active turn gracefully and sends this prompt immediately instead of queueing it.</summary>
    public bool Immediate { get; set; }
    /// <summary>Optional per-delivery collaboration identifier echoed on the resulting timeline turn entries; ignored by older hosts.</summary>
    public string? CollabDeliveryId { get; set; }
}

/// <summary>One inline mention of a prompt: the token as written (<c>@Codex（重构登录）</c>) and what it points at.</summary>
public sealed class AcpMentionMessage
{
    /// <summary><c>session</c> (an existing session of the host) or <c>agent</c> (an agent the conversation may start).</summary>
    public string Kind { get; set; } = "";
    /// <summary>The session's item id, or the agent's id.</summary>
    public string TargetId { get; set; } = "";
    public string Text { get; set; } = "";
    public string? AgentId { get; set; }
}

public sealed class AcpMentionTargetsRequestMessage
{
    /// <summary>The conversation being written in (it is left out of the sessions).</summary>
    public string ItemId { get; set; } = "";
    /// <summary>What follows the <c>@</c>; empty for everything.</summary>
    public string Query { get; set; } = "";
}

public sealed class AcpMentionTargetsMessage
{
    public List<AcpMentionTargetMessage> Targets { get; set; } = [];
}

/// <summary>Something a prompt can @-mention, with what the device needs to write its token and show it in a list.</summary>
public sealed class AcpMentionTargetMessage
{
    /// <summary><c>session</c> or <c>agent</c>.</summary>
    public string Kind { get; set; } = "";
    public string TargetId { get; set; } = "";
    /// <summary>The agent's name (<c>Codex</c>): the token's main part.</summary>
    public string Name { get; set; } = "";
    /// <summary>A session's title, which tells sessions of the same agent apart: <c>@Codex（重构登录）</c>.</summary>
    public string? Detail { get; set; }
    public string? AgentId { get; set; }
    /// <summary>A second line for the list: a session's branch and status.</summary>
    public string? Subtitle { get; set; }
    /// <summary>Optional search aliases (e.g. <c>antigravity</c>, <c>反重力</c>) for client-side mention filtering.</summary>
    public List<string>? Aliases { get; set; }
}

/// <summary>An answer to a card: <see cref="OptionId"/> for a permission; <see cref="Answers"/> for a question.</summary>
public sealed class AcpRespondMessage
{
    public string ItemId { get; set; } = "";
    /// <summary>The card's entry id.</summary>
    public string EntryId { get; set; } = "";
    public string? OptionId { get; set; }
    /// <summary>Question: the chosen choice ids by field id.</summary>
    public Dictionary<string, List<string>>? Answers { get; set; }
    /// <summary>Question: free text by field id.</summary>
    public Dictionary<string, string>? FreeText { get; set; }
}

public static class AcpOptionKinds
{
    public const string Model = "model";
    public const string Mode = "mode";
    public const string Permission = "permission";
    public const string Effort = "effort";
    public const string Fast = "fast";
    public const string Thinking = "thinking";
    public const string Custom = "custom";
}

public sealed class AcpSetOptionMessage
{
    public string ItemId { get; set; } = "";
    /// <summary>One of <see cref="AcpOptionKinds"/>.</summary>
    public string Kind { get; set; } = AcpOptionKinds.Model;
    public string Value { get; set; } = "";
    /// <summary>Target config option id when <see cref="Kind"/> is <see cref="AcpOptionKinds.Custom"/>.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ConfigId { get; set; }
}

/// <summary>Actions supported by <c>acp/switchAgent</c>.</summary>
public static class AcpSwitchAgentActions
{
    public const string Switch = "switch";
    public const string DiscardHandoff = "discardHandoff";
    public const string Revert = "revert";
}

/// <summary>Requests an in-session agent switch (or pending handoff management) on the host.</summary>
public sealed class AcpSwitchAgentMessage
{
    public string ItemId { get; set; } = "";
    /// <summary>One of <see cref="AcpSwitchAgentActions"/>; defaults to <see cref="AcpSwitchAgentActions.Switch"/>.</summary>
    public string Action { get; set; } = AcpSwitchAgentActions.Switch;
    /// <summary>Target agent catalog id when <see cref="Action"/> is <see cref="AcpSwitchAgentActions.Switch"/>.</summary>
    public string? TargetAgentId { get; set; }
    /// <summary>Whether to carry conversation context via portable handoff (default true).</summary>
    public bool CarryContext { get; set; } = true;
    /// <summary>
    /// True when <see cref="TargetBackendRef"/> is an explicit choice of backend (account or provider on the host); an
    /// empty reference then means the agent's own default login. Hosts without <c>acp.switchBackend</c> ignore it.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool ApplyBackend { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? TargetBackendRef { get; set; }
    /// <summary>The model to start the target engine with; null keeps the agent's default.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? TargetModelId { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? TargetEffortId { get; set; }
}

/// <summary>One ACP-capable agent available for mid-session switching on the host.</summary>
public sealed class AcpSwitchableAgentMessage
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string? Subtitle { get; set; }
    public bool IsCurrent { get; set; }
    public bool WasInSession { get; set; }

    /// <summary><c>available</c> when the host offers other accounts / providers for this agent, <c>locked</c> under a team policy; absent otherwise.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? BackendSwitch { get; set; }
    /// <summary>Accounts and managed providers of the host this agent can run on (only with <see cref="BackendSwitch"/> <c>available</c>).</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<AcpSwitchableBackendMessage>? Backends { get; set; }
    /// <summary>Models of the agent's own login (providers carry theirs in <see cref="AcpSwitchableBackendMessage.Models"/>).</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<AcpSwitchableModelMessage>? Models { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<AcpSwitchableEffortMessage>? Efforts { get; set; }
    /// <summary>On the running agent: the backend it runs on (empty for the default login) and its display name.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? CurrentBackendRef { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? CurrentBackendLabel { get; set; }
}

public static class AcpSwitchableBackendKinds
{
    public const string Account = "account";
    public const string Provider = "provider";
}

/// <summary>One account or provider an agent can run on (see <see cref="AcpSwitchableAgentMessage.Backends"/>).</summary>
public sealed class AcpSwitchableBackendMessage
{
    public string Ref { get; set; } = "";
    public string Label { get; set; } = "";
    public string? Meta { get; set; }
    public string Kind { get; set; } = AcpSwitchableBackendKinds.Account;
    public bool IsDefault { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<AcpSwitchableModelMessage>? Models { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<AcpSwitchableEffortMessage>? Efforts { get; set; }
}

public sealed class AcpSwitchableModelMessage
{
    public string Id { get; set; } = "";
    public string Label { get; set; } = "";
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Note { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ProviderName { get; set; }
}

public sealed class AcpSwitchableEffortMessage
{
    public string Id { get; set; } = "";
    public string Label { get; set; } = "";
}

/// <summary>Payload for <see cref="AcpEntryKinds.AgentSwitch"/> timeline dividers.</summary>
public sealed class AcpAgentSwitchMessage
{
    public string FromAgentId { get; set; } = "";
    public string FromAgentName { get; set; } = "";
    public string ToAgentId { get; set; } = "";
    public string ToAgentName { get; set; } = "";
    public string Status { get; set; } = "pending";
    public int TurnCount { get; set; }
    public int ChangedFileCount { get; set; }
    public bool IsDelta { get; set; }
    public string? ErrorMessage { get; set; }
}

/// <summary>One queued follow-up prompt waiting on the host while a turn runs.</summary>
public sealed class AcpQueuedPromptMessage
{
    public string Id { get; set; } = "";
    public string Text { get; set; } = "";
    /// <summary>Display names of attached images/files, when any.</summary>
    public List<string>? Attachments { get; set; }
}

/// <summary>Management actions supported by <c>acp/queueAction</c>.</summary>
public static class AcpQueueActions
{
    public const string SendNow = "sendNow";
    public const string MoveUp = "moveUp";
    public const string MoveDown = "moveDown";
    public const string Remove = "remove";
    public const string Clear = "clear";
}

/// <summary>Reorders, removes, clears, or immediately dispatches queued prompts on the host.</summary>
public sealed class AcpQueueActionMessage
{
    public string ItemId { get; set; } = "";
    /// <summary>One of <see cref="AcpQueueActions"/>.</summary>
    public string Action { get; set; } = "";
    /// <summary>Target queued prompt id; omitted for <see cref="AcpQueueActions.Clear"/>.</summary>
    public string? PromptId { get; set; }
}

/// <summary>Live session usage &amp; performance telemetry streamed from the host for the composer status bar and details card.</summary>
public sealed class AcpTelemetryMessage
{
    public double? CurrentTps { get; set; }
    public bool IsTpsEstimated { get; set; }
    public double? AverageTps { get; set; }
    public double? CacheHitRate { get; set; }
    public double? SessionCacheHitRate { get; set; }
    public bool IsStreaming { get; set; }
    public int TurnCount { get; set; }
    public long InputTokens { get; set; }
    public long OutputTokens { get; set; }
    public long CachedTokens { get; set; }
    public long ThoughtTokens { get; set; }
    public long TotalTokens { get; set; }
    public double? LastTurnDurationSeconds { get; set; }
    public long SessionDurationMs { get; set; }
    public long? ContextUsed { get; set; }
    public long? ContextSize { get; set; }
    public decimal? CostAmount { get; set; }
    public string? CostCurrency { get; set; }
    public int ToolCalls { get; set; }
    public int FailedToolCalls { get; set; }
    public string? ModelId { get; set; }
    public string? AgentName { get; set; }
}

/// <summary>Result of forking an active ACP conversation on the host.</summary>
public sealed class AcpForkResponseMessage
{
    public string ItemId { get; set; } = "";
    public string Title { get; set; } = "";
    public string? BotId { get; set; }
    public BotChatMessage? BotChat { get; set; }
}

/// <summary>One resumable historical ACP session reported by <c>acp/sessionList</c>.</summary>
public sealed class AcpSessionSummaryMessage
{
    public string SessionId { get; set; } = "";
    public string? Title { get; set; }
    public string? Cwd { get; set; }
    public string? UpdatedAt { get; set; }
    public bool IsCurrent { get; set; }
}

/// <summary>Response to <c>acp/sessionList</c>.</summary>
public sealed class AcpSessionListMessage
{
    public List<AcpSessionSummaryMessage> Sessions { get; set; } = [];
    public bool Supported { get; set; }
}

/// <summary>Loads an existing historical ACP session into the attached item.</summary>
public sealed class AcpSessionLoadRequestMessage
{
    public string ItemId { get; set; } = "";
    public string SessionId { get; set; } = "";
}

/// <summary>How much of a conversation goes over the wire.</summary>
public static class AcpLimits
{
    public const int SnapshotEntries = 40;
    public const int TextChars = 32 * 1024;
    public const int ToolOutputChars = 4 * 1024;
    public const int DiffLines = 200;
    public const int ComposerCommands = 64;
    public const int ComposerCommandNameChars = 128;
    public const int ComposerCommandDescriptionChars = 256;
    public const int ComposerCommandsUtf8Bytes = 32 * 1024;
    public const int PromptSuggestionChars = 1000;
}

/// <summary>Validates wire prompt suggestions identically across host and remote clients.</summary>
public static class AcpPromptSuggestionValidation
{
    public static string? Validate(string? text)
    {
        if (string.IsNullOrWhiteSpace(text) || text.Length > AcpLimits.PromptSuggestionChars)
        {
            return null;
        }
        var prompt = text.AsSpan().Trim();
        if (prompt.Equals("NO_PREDICTION", StringComparison.OrdinalIgnoreCase)) return null;
        if (prompt[0] is '{' or '[')
        {
            try
            {
                using var doc = JsonDocument.Parse(text);
                return null;
            }
            catch (JsonException)
            {
            }
        }
        return text;
    }
}
