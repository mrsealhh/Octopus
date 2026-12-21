using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Octopus.App.AgentGui.Live;

/// <summary>
/// Compact, NativeAOT-safe reader and writer for the persisted timeline snapshot stored at
/// <c>&lt;DataDirectory&gt;/sessions/&lt;itemId&gt;/timeline.json</c>.
/// Matches the exact JSON schema produced by Avalonia's <c>MultiAgentTimelineStore</c> so restored
/// multi-agent and forked sessions load immediately without losing cross-agent history.
/// </summary>
public static class AwMultiAgentTimelineLoader
{
    private const int MaxToolOutputChars = 4_096;
    private const int MaxThoughtChars = 4_096;

    public static string FilePathFor(string dataDirectory, string itemId) =>
        Path.Combine(dataDirectory, "sessions", SanitizeId(itemId), "timeline.json");

    public static bool Exists(string? dataDirectory, string? itemId)
    {
        if (string.IsNullOrWhiteSpace(dataDirectory) || string.IsNullOrWhiteSpace(itemId))
        {
            return false;
        }

        return File.Exists(FilePathFor(dataDirectory, itemId));
    }

    public static AwSavedTimelineDocument? TryLoad(string? dataDirectory, string? itemId)
    {
        if (string.IsNullOrWhiteSpace(dataDirectory) || string.IsNullOrWhiteSpace(itemId))
        {
            return null;
        }

        try
        {
            var path = FilePathFor(dataDirectory, itemId);
            if (!File.Exists(path))
            {
                return null;
            }

            var json = File.ReadAllText(path, Encoding.UTF8);
            return JsonSerializer.Deserialize(json, AwMultiAgentTimelineJsonContext.Default.AwSavedTimelineDocument);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }

    public static bool IsMultiAgentDocument(AwSavedTimelineDocument? document)
    {
        if (document is null || document.Entries.Count == 0)
        {
            return false;
        }

        string? firstAgentId = null;
        foreach (var entry in document.Entries)
        {
            if (string.Equals(entry.Kind, "agent_switch", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            if (string.Equals(entry.Kind, "assistant", StringComparison.OrdinalIgnoreCase)
                && !string.IsNullOrWhiteSpace(entry.AgentId))
            {
                if (firstAgentId is null)
                {
                    firstAgentId = entry.AgentId;
                }
                else if (!string.Equals(firstAgentId, entry.AgentId, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
        }

        return false;
    }

    /// <summary>Captures a serializable snapshot of <paramref name="messages"/> compatible with <c>timeline.json</c>.</summary>
    public static AwSavedTimelineDocument Capture(string itemId, IEnumerable<AwTimelineMessageItem> messages)
    {
        ArgumentNullException.ThrowIfNull(messages);

        var doc = new AwSavedTimelineDocument
        {
            Version = 1,
            ItemId = itemId ?? string.Empty,
            SavedAt = DateTimeOffset.UtcNow,
        };

        foreach (var item in messages)
        {
            switch (item.Kind)
            {
                case AwTimelineItemKind.User:
                    doc.Entries.Add(new AwSavedTimelineEntry
                    {
                        Kind = "user",
                        Text = item.Text,
                        Attachments = item.Attachments.Count > 0
                            ? item.Attachments.Select(static a => new AwSavedAttachment
                            {
                                Kind = a.IsImage ? "image" : "file",
                                Path = a.FullPath ?? a.Label,
                                Label = a.Label,
                            }).ToList()
                            : null,
                    });
                    break;

                case AwTimelineItemKind.Assistant:
                    var tools = item.ToolCalls.Count > 0
                        ? item.ToolCalls.Select(static t => new AwSavedToolCall
                        {
                            ToolCallId = t.Id,
                            Title = t.Title,
                            Kind = t.HasDiff ? "edit" : (!string.IsNullOrWhiteSpace(t.CommandPreview) ? "execute" : "other"),
                            Status = t.IsFailed ? "failed" : (t.IsDone ? "completed" : "in_progress"),
                            PrimaryPath = !string.IsNullOrWhiteSpace(t.DiffFilePath)
                                ? t.DiffFilePath
                                : (!string.IsNullOrWhiteSpace(t.Target) ? t.Target : null),
                            CommandText = string.IsNullOrWhiteSpace(t.CommandPreview) ? null : t.CommandPreview,
                            OutputText = Truncate(t.TerminalOutput, MaxToolOutputChars),
                            DiffText = BuildBoundedDiffText(t),
                        }).ToList()
                        : null;

                    doc.Entries.Add(new AwSavedTimelineEntry
                    {
                        Kind = "assistant",
                        AgentId = string.IsNullOrWhiteSpace(item.AgentId) ? null : item.AgentId,
                        AgentName = string.IsNullOrWhiteSpace(item.AuthorName) ? null : item.AuthorName,
                        Text = item.MarkdownText,
                        Thought = Truncate(item.ThinkingText, MaxThoughtChars),
                        Tools = tools,
                    });
                    break;

                case AwTimelineItemKind.System when item.Id.StartsWith("msg-switch-", StringComparison.Ordinal):
                    var arrowIdx = item.Text.IndexOf('→');
                    var fromName = arrowIdx > 0 ? item.Text[..arrowIdx].Trim() : string.Empty;
                    var toName = arrowIdx >= 0 && arrowIdx + 1 < item.Text.Length
                        ? item.Text[(arrowIdx + 1)..].Split('·')[0].Trim()
                        : item.AuthorName;
                    doc.Entries.Add(new AwSavedTimelineEntry
                    {
                        Kind = "agent_switch",
                        FromAgentName = string.IsNullOrWhiteSpace(fromName) ? null : fromName,
                        ToAgentId = string.IsNullOrWhiteSpace(item.AgentId) ? null : item.AgentId,
                        ToAgentName = string.IsNullOrWhiteSpace(toName) ? null : toName,
                        SwitchStatus = "Delivered",
                    });
                    break;
            }
        }

        return doc;
    }

    public static async Task SaveAsync(
        string dataDirectory,
        AwSavedTimelineDocument document,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(document);
        if (string.IsNullOrWhiteSpace(dataDirectory) || string.IsNullOrWhiteSpace(document.ItemId))
        {
            return;
        }

        try
        {
            var path = FilePathFor(dataDirectory, document.ItemId);
            var directory = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(directory))
            {
                Directory.CreateDirectory(directory);
            }

            var json = JsonSerializer.Serialize(document, AwMultiAgentTimelineJsonContext.Default.AwSavedTimelineDocument);
            var temp = path + ".tmp-" + Guid.NewGuid().ToString("N");
            try
            {
                await File.WriteAllTextAsync(temp, json, new UTF8Encoding(false), cancellationToken).ConfigureAwait(false);
                File.Move(temp, path, overwrite: true);
            }
            finally
            {
                if (File.Exists(temp))
                {
                    File.Delete(temp);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or OperationCanceledException)
        {
        }
    }

    private static string? BuildBoundedDiffText(AwToolCallStep step)
    {
        if (step.DiffLines.Count > 0)
        {
            var sb = new StringBuilder();
            for (var i = 0; i < step.DiffLines.Count; i++)
            {
                if (i > 0)
                {
                    sb.Append('\n');
                }

                sb.Append(step.DiffLines[i].Text);
                if (sb.Length >= MaxToolOutputChars)
                {
                    break;
                }
            }

            return Truncate(sb.ToString(), MaxToolOutputChars);
        }

        return Truncate(step.DiffModified, MaxToolOutputChars);
    }

    private static string? Truncate(string? text, int max)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        if (text.Length <= max)
        {
            return text;
        }

        var n = max;
        if (n > 0 && char.IsHighSurrogate(text[n - 1]))
        {
            n--;
        }

        return text[..n] + "…";
    }

    private static string SanitizeId(string id)
    {
        var sb = new StringBuilder(Math.Min(id.Length, 64));
        foreach (var c in id)
        {
            if (sb.Length >= 64)
            {
                break;
            }

            sb.Append(char.IsAsciiLetterOrDigit(c) || c is '-' or '_' ? c : '_');
        }

        return sb.Length == 0 ? "session" : sb.ToString();
    }
}

public sealed class AwSavedTimelineDocument
{
    public int Version { get; set; } = 1;

    public string ItemId { get; set; } = string.Empty;

    public DateTimeOffset SavedAt { get; set; } = DateTimeOffset.UtcNow;

    public List<AwSavedTimelineEntry> Entries { get; set; } = [];

    public AwSavedPendingHandoff? PendingHandoff { get; set; }
}

public sealed class AwSavedTimelineEntry
{
    public string Kind { get; set; } = string.Empty;

    public string? Text { get; set; }

    public string? Thought { get; set; }

    public string? AgentId { get; set; }

    public string? AgentName { get; set; }

    public string? BackendRef { get; set; }

    public string? ErrorText { get; set; }

    public string? StopReason { get; set; }

    public string? StopKind { get; set; }

    public List<AwSavedAttachment>? Attachments { get; set; }

    public List<AwSavedToolCall>? Tools { get; set; }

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

public sealed class AwSavedAttachment
{
    public string Kind { get; set; } = "file";

    public string Path { get; set; } = string.Empty;

    public string Label { get; set; } = string.Empty;
}

public sealed class AwSavedToolCall
{
    public string ToolCallId { get; set; } = string.Empty;

    public string Title { get; set; } = string.Empty;

    public string Kind { get; set; } = "other";

    public string Status { get; set; } = "completed";

    public string? PrimaryPath { get; set; }

    public string? CommandText { get; set; }

    public string? InputSummary { get; set; }

    public int? ExitCode { get; set; }

    public string? OutputText { get; set; }

    public string? DiffText { get; set; }
}

public sealed class AwSavedPendingHandoff
{
    public string FromAgentId { get; set; } = string.Empty;

    public string FromAgentName { get; set; } = string.Empty;

    public string ToAgentId { get; set; } = string.Empty;

    public string ToAgentName { get; set; } = string.Empty;

    public string PromptPrelude { get; set; } = string.Empty;

    public string? NotePath { get; set; }

    public int TurnCount { get; set; }

    public int ChangedFileCount { get; set; }

    public bool IsDelta { get; set; }

    public bool IsFork { get; set; }
}

[JsonSourceGenerationOptions(
    GenerationMode = JsonSourceGenerationMode.Metadata,
    WriteIndented = false,
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    PropertyNameCaseInsensitive = true)]
[JsonSerializable(typeof(AwSavedTimelineDocument))]
internal sealed partial class AwMultiAgentTimelineJsonContext : JsonSerializerContext;
