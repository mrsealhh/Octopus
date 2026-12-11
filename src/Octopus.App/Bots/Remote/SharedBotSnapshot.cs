using System.Runtime.CompilerServices;
using Octopus.Core.Bots;
using Octopus.Remote.Protocol;

namespace Octopus.App.Bots.Remote;

/// <summary>Projects the host's wire snapshot into the same models the desktop panels display.</summary>
internal static class SharedBotSnapshot
{
    private static readonly ConditionalWeakTable<BotMessage, LegacyModel> LegacyModels = new();

    /// <summary>Original hosts expose the saved default through their share link, before Model existed in the DTO.</summary>
    public static string? ModelOf(BotMessage message) => message.SettingsVersion >= 1 || message.Model is not null
        ? message.Model
        : LegacyModels.GetValue(message, static snapshot => new LegacyModel(snapshot)).Value;

    private sealed class LegacyModel(BotMessage snapshot)
    {
        public string? Value { get; } = BotShareCodec.TryDecodeString(snapshot.ShareLink, out var payload, out _) && payload?.AgentId == snapshot.AgentId
            ? payload.Model : null;
    }

    public static BotDefinition ToDefinition(string hostId, BotMessage message) => new()
    {
        Id = message.Id,
        Name = message.Name,
        Slug = message.Slug,
        HostDeviceKey = "remote:" + hostId,
        Color = message.Color,
        Icon = message.Icon,
        Image = message.Image,
        AgentId = message.AgentId,
        Model = ModelOf(message),
        BackendRef = message.BackendRef,
        Soul = message.SoulSummary,
        IsPaused = message.IsPaused,
        LookAroundEnabled = message.LookAroundEnabled,
        LookAroundIntervalHours = message.LookAroundIntervalHours,
        TidyUpMemoryEnabled = message.TidyUpMemoryEnabled,
        StaleAfterDays = message.StaleAfterDays,
        PermissionMode = message.PermissionMode,
        WhoCanAsk = message.WhoCanAsk,
        NotifyNeedsPermission = message.NotifyNeedsPermission,
        NotifyTaskCompleted = message.NotifyTaskCompleted,
        NotifyUnableToComplete = message.NotifyUnableToComplete,
        HomeChatId = message.HomeChatId,
        Chats = message.Chats.Select(c => new BotChat
        {
            Id = c.Id,
            Title = c.Title,
            Subtitle = c.Subtitle,
            AgentId = c.AgentId,
            IsOpen = c.IsOpen,
            LastActivityAt = c.LastActivityAt,
            ClosedAt = c.ClosedAt,
            Kind = Enum.TryParse<BotChatKind>(c.Kind, true, out var kind) ? kind : BotChatKind.Chat,
            Status = c.Activity switch
            {
                ItemActivities.Working => BotChatStatus.Working,
                ItemActivities.Waiting => BotChatStatus.NeedsYou,
                _ => BotChatStatus.Idle,
            },
        }).ToList(),
        Items = message.Items.Select(i => new BotWorkItem
        {
            Id = i.Id,
            Number = i.Number,
            Title = i.Title,
            Question = i.Question,
            Options = i.Options,
            ChatId = i.ChatId,
            Meta = i.Meta,
            Status = BotWorkItemStatusFormatter.ParseWireValue(i.Status),
        }).ToList(),
        Connectors = message.Connectors.Select(c => new BotConnectorBinding
        {
            Id = c.Id,
            AppId = c.AppId,
            DisplayName = c.DisplayName,
            Url = c.Url,
            Transport = c.Transport,
            AuthMode = c.AuthMode,
            HasSecret = c.HasSecret,
            Enabled = c.Enabled,
        }).ToList(),
    };
}
