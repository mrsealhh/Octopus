using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Octopus.App.AgentGui;

/// <summary>
/// Compact, NativeAOT-safe local snapshot of a multi-agent GUI session's combined timeline so app restarts
/// restore the full cross-agent history (e.g. Claude → divider → Codex → divider → Claude) without depending
/// on any single CLI's isolated disk transcript.
/// Single-agent sessions that never switched agents never write to this store (zero overhead).
/// </summary>
internal static class MultiAgentTimelineStore
{
    private const int MaxToolOutputChars = 4_096;
    private const int MaxThoughtChars = 4_096;
    private const int MaxHandoffPreviewChars = 16_000;

    public static string FilePathFor(string dataDirectory, string itemId) =>
        Path.Combine(dataDirectory, "sessions", SanitizeId(itemId), "timeline.json");

    /// <summary>Captures an immutable serializable snapshot on the UI thread (safe to flush on a background thread).</summary>
    public static MultiAgentTimelineDocument Capture(
        string itemId,
        IEnumerable<AgentTimelineItem> timeline,
        PendingSessionHandoff? pendingHandoff)
    {
        var doc = new MultiAgentTimelineDocument
        {
            Version = 1,
            ItemId = itemId,
            SavedAt = DateTimeOffset.UtcNow,
        };

        foreach (var item in timeline)
        {
            switch (item)
            {
                case UserTurnItem user:
                    doc.Entries.Add(new SavedTimelineEntry
                    {
                        Kind = "user",
                        Text = user.PromptText,
                        Attachments = user.Attachments.Count > 0
                            ? user.Attachments.Select(a => new SavedAttachment
                            {
                                Kind = a.Attachment.Kind,
                                Path = a.Attachment.Path,
                                Label = a.Label,
                            }).ToList()
                            : null,
                    });
                    break;

                case AssistantTurnItem assistant:
                    var tools = assistant.ToolCalls.Count > 0
                        ? assistant.ToolCalls.Select(t => new SavedToolCall
                        {
                            ToolCallId = t.ToolCallId,
                            Title = t.DisplayTitle,
                            Kind = t.Kind,
                            Status = t.Status,
                            PrimaryPath = t.PrimaryPath,
                            CommandText = t.CommandText,
                            InputSummary = t.InputSummary,
                            ExitCode = t.ExitCode,
                            OutputText = t.ReadBoundedOutputPreview(MaxToolOutputChars),
                            DiffText = t.ReadBoundedDiffPreview(MaxToolOutputChars),
                        }).ToList()
                        : null;
                    doc.Entries.Add(new SavedTimelineEntry
                    {
                        Kind = "assistant",
                        AgentId = assistant.AgentId,
                        AgentName = assistant.AgentName,
                        BackendRef = assistant.BackendRef,
                        Text = assistant.CopyReplyValue ?? assistant.MarkdownText,
                        Thought = Truncate(assistant.ThoughtText, MaxThoughtChars),
                        ErrorText = assistant.HasError ? assistant.ErrorText : null,
                        StopReason = assistant.StopReason,
                        StopKind = assistant.StopKind,
                        Tools = tools,
                    });
                    break;

                case AgentSwitchDividerItem divider:
                    doc.Entries.Add(new SavedTimelineEntry
                    {
                        Kind = "agent_switch",
                        FromAgentId = divider.FromAgentId,
                        FromAgentName = divider.FromAgentName,
                        ToAgentId = divider.ToAgentId,
                        ToAgentName = divider.ToAgentName,
                        SwitchStatus = divider.Status.ToString(),
                        TurnCount = divider.TurnCount,
                        ChangedFileCount = divider.ChangedFileCount,
                        IsDelta = divider.IsDelta,
                        NotePath = divider.NotePath,
                        HandoffPreview = Truncate(divider.HandoffPreview, MaxHandoffPreviewChars),
                        ErrorText = divider.ErrorMessage,
                    });
                    break;
            }
        }

        if (pendingHandoff is { IncludeContext: true })
        {
            doc.PendingHandoff = new SavedPendingHandoff
            {
                FromAgentId = pendingHandoff.FromAgentId,
                FromAgentName = pendingHandoff.FromAgentName,
                ToAgentId = pendingHandoff.ToAgentId,
                ToAgentName = pendingHandoff.ToAgentName,
                PromptPrelude = Truncate(pendingHandoff.PromptPrelude, MaxHandoffPreviewChars) ?? "",
                NotePath = pendingHandoff.NotePath,
                TurnCount = pendingHandoff.TurnCount,
                ChangedFileCount = pendingHandoff.ChangedFileCount,
                IsDelta = pendingHandoff.IsDelta,
            };
        }

        return doc;
    }

    public static async Task SaveAsync(string dataDirectory, MultiAgentTimelineDocument document, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(dataDirectory) || string.IsNullOrWhiteSpace(document.ItemId))
        {
            return;
        }
        try
        {
            var path = FilePathFor(dataDirectory, document.ItemId);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var json = JsonSerializer.Serialize(document, MultiAgentTimelineJsonContext.Default.MultiAgentTimelineDocument);
            var temp = path + ".tmp-" + Guid.NewGuid().ToString("N");
            try
            {
                await File.WriteAllTextAsync(temp, json, new UTF8Encoding(false), ct).ConfigureAwait(false);
                File.Move(temp, path, overwrite: true);
            }
            finally
            {
                if (File.Exists(temp)) File.Delete(temp);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or OperationCanceledException)
        {
        }
    }

    public static MultiAgentTimelineDocument? TryLoad(string dataDirectory, string itemId)
    {
        if (string.IsNullOrWhiteSpace(dataDirectory) || string.IsNullOrWhiteSpace(itemId))
        {
            return null;
        }
        try
        {
            var path = FilePathFor(dataDirectory, itemId);
            if (!File.Exists(path)) return null;
            var json = File.ReadAllText(path, Encoding.UTF8);
            return JsonSerializer.Deserialize(json, MultiAgentTimelineJsonContext.Default.MultiAgentTimelineDocument);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }

    private static string? Truncate(string? text, int max)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        if (text.Length <= max) return text;
        var n = max;
        if (n > 0 && char.IsHighSurrogate(text[n - 1])) n--;
        return text[..n] + "…";
    }

    private static string SanitizeId(string id)
    {
        var sb = new StringBuilder(Math.Min(id.Length, 64));
        foreach (var c in id)
        {
            if (sb.Length >= 64) break;
            sb.Append(char.IsAsciiLetterOrDigit(c) || c is '-' or '_' ? c : '_');
        }
        return sb.Length == 0 ? "session" : sb.ToString();
    }
}

internal sealed class MultiAgentTimelineDocument
{
    public int Version { get; set; } = 1;
    public string ItemId { get; set; } = "";
    public DateTimeOffset SavedAt { get; set; } = DateTimeOffset.UtcNow;
    public List<SavedTimelineEntry> Entries { get; set; } = [];
    public SavedPendingHandoff? PendingHandoff { get; set; }
}

internal sealed class SavedTimelineEntry
{
    public string Kind { get; set; } = "";
    public string? Text { get; set; }
    public string? Thought { get; set; }
    public string? AgentId { get; set; }
    public string? AgentName { get; set; }
    public string? BackendRef { get; set; }
    public string? ErrorText { get; set; }
    public string? StopReason { get; set; }
    public string? StopKind { get; set; }
    public List<SavedAttachment>? Attachments { get; set; }
    public List<SavedToolCall>? Tools { get; set; }

    // Agent switch divider fields
    public string? FromAgentId { get; set; }
    public string? FromAgentName { get; set; }
    public string? ToAgentId { get; set; }
    public string? ToAgentName { get; set; }
    public string? SwitchStatus { get; set; }
    public int TurnCount { get; set; }
    public int ChangedFileCount { get; set; }
    public bool IsDelta { get; set; }
    public string? NotePath { get; set; }
    public string? HandoffPreview { get; set; }
}

internal sealed class SavedAttachment
{
    public string Kind { get; set; } = "file";
    public string Path { get; set; } = "";
    public string Label { get; set; } = "";
}

internal sealed class SavedToolCall
{
    public string ToolCallId { get; set; } = "";
    public string Title { get; set; } = "";
    public string Kind { get; set; } = "other";
    public string Status { get; set; } = "completed";
    public string? PrimaryPath { get; set; }
    public string? CommandText { get; set; }
    public string? InputSummary { get; set; }
    public int? ExitCode { get; set; }
    public string? OutputText { get; set; }
    public string? DiffText { get; set; }
}

internal sealed class SavedPendingHandoff
{
    public string FromAgentId { get; set; } = "";
    public string FromAgentName { get; set; } = "";
    public string ToAgentId { get; set; } = "";
    public string ToAgentName { get; set; } = "";
    public string PromptPrelude { get; set; } = "";
    public string? NotePath { get; set; }
    public int TurnCount { get; set; }
    public int ChangedFileCount { get; set; }
    public bool IsDelta { get; set; }
}

[JsonSourceGenerationOptions(
    WriteIndented = false,
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(MultiAgentTimelineDocument))]
internal sealed partial class MultiAgentTimelineJsonContext : JsonSerializerContext;
