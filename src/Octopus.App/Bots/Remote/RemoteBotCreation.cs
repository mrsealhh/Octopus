using Octopus.Core.Bots;
using Octopus.Remote.Client;
using Octopus.Remote.Protocol;

namespace Octopus.App.Bots.Remote;

internal sealed class RemoteBotCreationException(BotMessage created, string message, Exception cause) : InvalidOperationException(message, cause)
{
    public BotMessage Created { get; } = created;
}

/// <summary>Creates on the chosen host and verifies its saved defaults, including hosts predating Model in bot/create.</summary>
internal static class RemoteBotCreation
{
    public static async Task<BotMessage> CreateAsync(RemoteHostClient client, NewBotRequest request, CancellationToken cancellationToken)
    {
        var available = await client.ListAgentsAsync(cancellationToken);
        var agent = available.FirstOrDefault(a => a.Id == request.AgentId && SharedBotsViewModel.IsGuiAgent(a))
            ?? throw new InvalidOperationException("主机当前未提供所选的图形智能体。请检查该机的安装和启用状态。");
        var model = string.IsNullOrWhiteSpace(request.Model) ? null : request.Model.Trim();
        var backendRef = Octopus.Runtime.Remote.HostProviderSettingsHelper.NormalizeHostBackendRef(request.BackendRef);
        var isProviderModel = model is not null
            && agent.Providers.Any(p => p.Models.Any(m => string.Equals(m.Id, model, StringComparison.OrdinalIgnoreCase)));
        if (model is not null && !agent.AllowCustomModel && agent.DefaultModel != model && agent.Models.All(m => m.Id != model) && !isProviderModel)
        {
            throw new InvalidOperationException("所选模型不在主机提供的模型列表中，请重新打开创建对话框选择。");
        }

        BotMessage? created = null;
        try
        {
            // Original hosts already import a model before creating the Home session. Never patch
            // the model after creation: that can leave the already-created session on the wrong model.
            created = model is not null && !client.HostHello.Capabilities.Contains(RemoteMethods.CapabilityBotCreateModel)
                ? await client.ImportBotAsync(BotShareCodec.Encode(BuildLegacyPayload(request, model)), cancellationToken)
                : await client.CreateBotAsync(new CreateBotMessage
                {
                    Name = request.Name,
                    AgentId = request.AgentId,
                    Model = model,
                    BackendRef = backendRef,
                    TemplateId = request.TemplateId,
                    Color = request.Color,
                    Soul = request.Soul,
                }, cancellationToken);
            var persisted = (await client.ListBotsAsync(cancellationToken)).FirstOrDefault(b => b.Id == created.Id);
            if (persisted is not null) created = persisted;
            if (persisted is null || !Matches(persisted, request.AgentId, model))
            {
                throw new InvalidOperationException("主机回读结果与所选智能体或默认模型不一致。");
            }
            return persisted;
        }
        catch (Exception e) when (created is not null && e is IOException or RemoteException or InvalidOperationException or OperationCanceledException or ObjectDisposedException)
        {
            throw new RemoteBotCreationException(created, $"Bot“{created.Name}”已在主机创建，但未能确认所选智能体和默认模型已保存。请检查该 Bot 的设置后再使用，避免重复创建。{e.Message}", e);
        }
    }

    // Deliberately construct from the form, never from another Bot's export: no history, memory,
    // connectors or custom settings are copied. Payload defaults match normal new-Bot defaults.
    internal static BotSharePayload BuildLegacyPayload(NewBotRequest request, string model) => new()
    {
        Name = request.Name,
        AgentId = request.AgentId,
        Model = model,
        Color = request.Color ?? "",
        TemplateId = request.TemplateId,
        SoulMarkdown = request.Soul,
    };

    private static bool Matches(BotMessage bot, string agent, string? model) => bot.AgentId == agent && SameModel(SharedBotSnapshot.ModelOf(bot), model);
    private static bool SameModel(string? left, string? right) => string.Equals(
        string.IsNullOrWhiteSpace(left) ? null : left.Trim(), string.IsNullOrWhiteSpace(right) ? null : right.Trim(), StringComparison.Ordinal);
}
