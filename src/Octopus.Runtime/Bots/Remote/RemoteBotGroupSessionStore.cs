using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Octopus.App.Bots.Groups;

namespace Octopus.App.Bots.Remote;

/// <summary>Only dedicated chats created by this executor are eligible; titles are never used to adopt existing chats.</summary>
internal sealed class RemoteBotGroupSessionStore(string folder)
{
    private readonly object _gate = new();

    public RemoteBotGroupSessionState? Read(string hostId, string botId, string logicalChatId)
    {
        lock (_gate)
        {
            var path = FilePath(hostId, botId, logicalChatId);
            if (!File.Exists(path)) return null;
            var state = JsonSerializer.Deserialize(File.ReadAllText(path), RemoteBotGroupStateJsonContext.Default.RemoteBotGroupSessionState)
                ?? throw new InvalidDataException("The remote group session record is empty.");
            if (state.HostId != hostId || state.BotId != botId || state.LogicalChatId != logicalChatId || string.IsNullOrWhiteSpace(state.ActualChatId))
            {
                throw new InvalidDataException("The remote group session record does not match its member.");
            }
            return state;
        }
    }

    public void Save(RemoteBotGroupSessionState state)
    {
        lock (_gate)
        {
            Directory.CreateDirectory(folder);
            var path = FilePath(state.HostId, state.BotId, state.LogicalChatId);
            var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                using (var file = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    JsonSerializer.Serialize(file, state, RemoteBotGroupStateJsonContext.Default.RemoteBotGroupSessionState);
                    file.Flush(flushToDisk: true);
                }
                File.Move(temporary, path, overwrite: true);
            }
            finally
            {
                if (File.Exists(temporary)) File.Delete(temporary);
            }
        }
    }

    private string FilePath(string hostId, string botId, string logicalChatId)
    {
        // Length prefixes keep arbitrary identifiers distinct and the digest keeps them out of filesystem paths.
        var key = $"{hostId.Length}:{hostId}{botId.Length}:{botId}{logicalChatId.Length}:{logicalChatId}";
        return Path.Combine(folder, Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key))) + ".json");
    }
}

internal sealed class RemoteBotGroupSessionState
{
    public string HostId { get; set; } = "";
    public string BotId { get; set; } = "";
    public string LogicalChatId { get; set; } = "";
    public string ActualChatId { get; set; } = "";
    public string GroupId { get; set; } = "";
    public string? ThreadId { get; set; }
    // Persist BEFORE sending. An interrupted RPC must never be retried as a new prompt after a restart.
    public HashSet<string> AttemptedOperations { get; set; } = new(StringComparer.Ordinal);

    public void Validate(BotGroupRemoteTurn turn)
    {
        if (GroupId != turn.GroupId || ThreadId != turn.ThreadId)
        {
            throw new InvalidOperationException("This remote member session already belongs to a different group room.");
        }
        if (AttemptedOperations.Contains(turn.OperationId))
        {
            throw new InvalidOperationException("This remote group turn was already attempted. Inspect its member conversation; it will not be sent twice.");
        }
    }
}

[JsonSerializable(typeof(RemoteBotGroupSessionState))]
internal sealed partial class RemoteBotGroupStateJsonContext : JsonSerializerContext;
