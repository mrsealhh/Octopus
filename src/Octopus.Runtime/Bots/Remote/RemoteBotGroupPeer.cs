using Octopus.Remote.Client;
using Octopus.Remote.Protocol;

namespace Octopus.App.Bots.Remote;

/// <summary>The existing paired connection, separated only so execution can be tested without starting an agent.</summary>
internal interface IRemoteBotGroupPeer
{
    bool SupportsExecution { get; }
    Task Completion { get; }
    event Action<AcpUpdateMessage>? Updated;
    Task<IReadOnlyList<BotMessage>> ListBotsAsync(CancellationToken ct);
    Task<IReadOnlyList<AgentMessage>> ListAgentsAsync(CancellationToken ct);
    Task<BotChatMessage> CreateChatAsync(string botId, string title, CancellationToken ct);
    Task<BotChatMessage> OpenChatAsync(string botId, string chatId, CancellationToken ct);
    Task<AcpSnapshotMessage> AttachAsync(string chatId, CancellationToken ct);
    Task PromptAsync(string chatId, string text, CancellationToken ct);
    Task CancelAsync(string chatId, CancellationToken ct);
    Task RespondAsync(AcpRespondMessage response, CancellationToken ct);
}

internal sealed class RemoteBotGroupPeer(RemoteHostClient client) : IRemoteBotGroupPeer
{
    public bool SupportsExecution => client.SupportsBots && client.SupportsAcpGui;
    public Task Completion => client.Completion;
    public event Action<AcpUpdateMessage>? Updated
    {
        add => client.AcpUpdated += value;
        remove => client.AcpUpdated -= value;
    }

    public Task<BotChatMessage> CreateChatAsync(string botId, string title, CancellationToken ct) =>
        client.CreateBotChatAsync(new CreateBotChatMessage { BotId = botId, Title = title }, ct);
    public Task<IReadOnlyList<BotMessage>> ListBotsAsync(CancellationToken ct) => client.ListBotsAsync(ct);
    public Task<IReadOnlyList<AgentMessage>> ListAgentsAsync(CancellationToken ct) => client.ListAgentsAsync(ct);
    public Task<BotChatMessage> OpenChatAsync(string botId, string chatId, CancellationToken ct) => client.OpenBotChatAsync(botId, chatId, ct);
    public Task<AcpSnapshotMessage> AttachAsync(string chatId, CancellationToken ct) => client.AttachConversationAsync(chatId, ct);
    public Task PromptAsync(string chatId, string text, CancellationToken ct) => client.SendPromptAsync(chatId, text, cancellationToken: ct);
    public Task CancelAsync(string chatId, CancellationToken ct) => client.CancelTurnAsync(chatId, ct);
    public Task RespondAsync(AcpRespondMessage response, CancellationToken ct) => client.RespondAsync(response, ct);
}
