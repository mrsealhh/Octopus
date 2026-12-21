using System.Globalization;
using AwA.Arc;
using AwAUI.Svg;
using Octopus.App.Composition;
using Octopus.App.Localization;
using Octopus.App.Plugins.Live;
using Octopus.Core.Bots;
using Octopus.Core.Bots.Channels;
using Octopus.Core.Plugins;
using Octopus.Plugins.Catalog;
using Octopus.Plugins.Runtime;

namespace Octopus.App.Bots;

/// <summary>Lucide SVG icons used across Bots views that are not part of the base ArcIcons subset.</summary>
public static class AwBotIcons
{
    public static SvgDocument Bot { get; } = SvgDocument.Parse(
        """<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round"><path d="M12 8V4H8"/><rect width="16" height="12" x="4" y="8" rx="2"/><path d="M2 14h2"/><path d="M20 14h2"/><path d="M15 13v2"/><path d="M9 13v2"/></svg>""");

    public static SvgDocument Home { get; } = SvgDocument.Parse(
        """<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round"><path d="M15 21v-8a1 1 0 0 0-1-1h-4a1 1 0 0 0-1 1v8"/><path d="M3 10a2 2 0 0 1 .709-1.528l7-5.999a2 2 0 0 1 2.582 0l7 5.999A2 2 0 0 1 21 10v9a2 2 0 0 1-2 2H5a2 2 0 0 1-2-2z"/></svg>""");

    public static SvgDocument Radio { get; } = SvgDocument.Parse(
        """<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round"><path d="M4.9 19.1C1 15.2 1 8.8 4.9 4.9"/><path d="M7.8 16.2c-2.3-2.3-2.3-6.1 0-8.5"/><circle cx="12" cy="12" r="2"/><path d="M16.2 7.8c2.3 2.3 2.3 6.1 0 8.5"/><path d="M19.1 4.9C23 8.8 23 15.1 19.1 19"/></svg>""");

    public static SvgDocument Plug { get; } = SvgDocument.Parse(
        """<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round"><path d="M12 22v-5"/><path d="M9 8V2"/><path d="M15 8V2"/><path d="M18 8v5a4 4 0 0 1-4 4h-4a4 4 0 0 1-4-4V8Z"/></svg>""");

    public static SvgDocument Moon { get; } = SvgDocument.Parse(
        """<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round"><path d="M12 3a6 6 0 0 0 9 9 9 9 0 1 1-9-9Z"/></svg>""");

    public static SvgDocument Tags { get; } = SvgDocument.Parse(
        """<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round"><path d="m15 5 6.3 6.3a2.4 2.4 0 0 1 0 3.4L17 19"/><path d="M9.586 5.586A2 2 0 0 0 8.172 5H3a1 1 0 0 0-1 1v5.172a2 2 0 0 0 .586 1.414L8.29 18.29a2.426 2.426 0 0 0 3.42 0l3.58-3.58a2.426 2.426 0 0 0 0-3.42z"/><circle cx="6.5" cy="9.5" r=".5" fill="currentColor"/></svg>""");

    public static SvgDocument GitPullRequest { get; } = SvgDocument.Parse(
        """<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round"><circle cx="18" cy="18" r="3"/><circle cx="6" cy="6" r="3"/><path d="M13 6h3a2 2 0 0 1 2 2v7"/><line x1="6" x2="6" y1="9" y2="21"/></svg>""");

    public static SvgDocument CalendarClock { get; } = SvgDocument.Parse(
        """<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round"><path d="M21 7.5V6a2 2 0 0 0-2-2H5a2 2 0 0 0-2 2v14a2 2 0 0 0 2 2h3.5"/><path d="M16 2v4"/><path d="M8 2v4"/><path d="M3 10h5"/><path d="M17.5 17.5 16 16.3V14"/><circle cx="16" cy="16" r="6"/></svg>""");

    public static SvgDocument CalendarRange { get; } = SvgDocument.Parse(
        """<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round"><rect width="18" height="18" x="3" y="4" rx="2"/><path d="M16 2v4"/><path d="M3 10h18"/><path d="M8 2v4"/><path d="M17 14h-6"/><path d="M13 18H7"/><path d="M7 14h.01"/><path d="M17 18h.01"/></svg>""");

    public static SvgDocument ListCollapse { get; } = SvgDocument.Parse(
        """<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round"><path d="m3 10 2.5-2.5L3 5"/><path d="m3 19 2.5-2.5L3 14"/><path d="M10 6h11"/><path d="M10 12h11"/><path d="M10 18h11"/></svg>""");

    public static SvgDocument MessageCircle { get; } = SvgDocument.Parse(
        """<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round"><path d="M7.9 20A9 9 0 1 0 4 16.1L2 22Z"/></svg>""");

    public static SvgDocument Feather { get; } = SvgDocument.Parse(
        """<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round"><path d="M12.67 19a2 2 0 0 0 1.416-.588l6.154-6.172a6 6 0 0 0-8.49-8.49L5.586 9.914A2 2 0 0 0 5 11.328V18a1 1 0 0 0 1 1z"/><path d="M16 8 2 22"/><path d="M17.5 15H9"/></svg>""");

    public static SvgDocument MessageSquareDot { get; } = SvgDocument.Parse(
        """<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round"><path d="M11.7 3H5a2 2 0 0 0-2 2v16l4-4h12a2 2 0 0 0 2-2v-2.7"/><circle cx="18" cy="6" r="3"/></svg>""");

    public static SvgDocument Building2 { get; } = SvgDocument.Parse(
        """<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round"><path d="M6 22V4a2 2 0 0 1 2-2h8a2 2 0 0 1 2 2v18Z"/><path d="M6 12H4a2 2 0 0 0-2 2v6a2 2 0 0 0 2 2h2"/><path d="M18 9h2a2 2 0 0 1 2 2v9a2 2 0 0 1-2 2h-2"/><path d="M10 6h4"/><path d="M10 10h4"/><path d="M10 14h4"/><path d="M10 18h4"/></svg>""");

    public static SvgDocument Gamepad2 { get; } = SvgDocument.Parse(
        """<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round"><line x1="6" x2="10" y1="11" y2="11"/><line x1="8" x2="8" y1="9" y2="13"/><line x1="15" x2="15.01" y1="12" y2="12"/><line x1="18" x2="18.01" y1="10" y2="10"/><path d="M17.32 5H6.68a4 4 0 0 0-3.978 3.59c-.006.052-.01.101-.017.152C2.604 9.416 2 14.456 2 16a3 3 0 0 0 3 3c1 0 1.5-.5 2-1l1.414-1.414A2 2 0 0 1 9.828 16h4.344a2 2 0 0 1 1.414.586L17 18c.5.5 1 1 2 1a3 3 0 0 0 3-3c0-1.545-.604-6.584-.685-7.258-.007-.05-.011-.1-.017-.151A4 4 0 0 0 17.32 5z"/></svg>""");

    public static SvgDocument Cable { get; } = SvgDocument.Parse(
        """<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round"><path d="M17 21v-2a1 1 0 0 1-1-1v-1a2 2 0 0 1 2-2h2a2 2 0 0 1 2 2v1a1 1 0 0 1-1 1"/><path d="M19 15V6.5a1 1 0 0 0-7 0v11a1 1 0 0 1-7 0V9"/><path d="M21 21v-2h-4"/><path d="M3 5h4V3"/><path d="M7 5a1 1 0 0 1 1 1v1a2 2 0 0 1-2 2H4a2 2 0 0 1-2-2V6a1 1 0 0 1 1-1V3"/></svg>""");

    public static SvgDocument Store { get; } = SvgDocument.Parse(
        """<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round"><path d="m2 7 4.41-4.41A2 2 0 0 1 7.83 2h8.34a2 2 0 0 1 1.42.59L22 7"/><path d="M4 12v8a2 2 0 0 0 2 2h12a2 2 0 0 0 2-2v-8"/><path d="M15 22v-4a2 2 0 0 0-2-2h-2a2 2 0 0 0-2 2v4"/><path d="M2 7h20"/><path d="M22 7v3a2 2 0 0 1-2 2a2.7 2.7 0 0 1-1.59-.63.7.7 0 0 0-.82 0A2.7 2.7 0 0 1 16 12a2.7 2.7 0 0 1-1.59-.63.7.7 0 0 0-.82 0A2.7 2.7 0 0 1 12 12a2.7 2.7 0 0 1-1.59-.63.7.7 0 0 0-.82 0A2.7 2.7 0 0 1 8 12a2.7 2.7 0 0 1-1.59-.63.7.7 0 0 0-.82 0A2.7 2.7 0 0 1 4 12a2 2 0 0 1-2-2V7"/></svg>""");

    public static SvgDocument Cat { get; } = SvgDocument.Parse(
        """<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round"><path d="M12 5c.67 0 1.35.09 2 .26 1.78-2 5.03-2.84 6.42-2.26 1.4.58-.42 7-.42 7 .57 1.07 1 2.24 1 3.44C21 17.9 16.97 21 12 21s-9-3-9-7.56c0-1.25.5-2.4 1-3.44 0 0-1.89-6.42-.5-7 1.39-.58 4.72.23 6.5 2.23A9.04 9.04 0 0 1 12 5Z"/><path d="M8 14v.5"/><path d="M16 14v.5"/><path d="M11.25 16.25h1.5L12 17l-.75-.75Z"/></svg>""");

    public static SvgDocument Dog { get; } = SvgDocument.Parse(
        """<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round"><path d="M11.25 16.25h1.5L12 17l-.75-.75Z"/><path d="M16 14v.5"/><path d="M4.42 11.247A13.152 13.152 0 0 0 4 14.556C4 18.728 7.582 21 12 21s8-2.272 8-6.444a11.702 11.702 0 0 0-.493-3.309"/><path d="M8 14v.5"/><path d="M8.5 8.5c-.384 1.05-1.083 2.028-2.344 2.5-1.931.722-3.576-.297-3.656-1-.113-.994 1.177-6.53 4-7 1.923-.321 3.651.845 3.651 2.235A7.497 7.497 0 0 1 14 5.277c0-1.39 1.844-2.598 3.767-2.277 2.823.47 4.113 6.006 4 7-.08.703-1.725 1.722-3.656 1-1.261-.472-1.855-1.45-2.239-2.5"/></svg>""");

    public static SvgDocument Bird { get; } = SvgDocument.Parse(
        """<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round"><path d="M16 7h.01"/><path d="M3.4 18H12a8 8 0 0 0 8-8V7a4 4 0 0 0-7.28-2.3L2 20"/><path d="m20 7 2 .5-2 .5"/><path d="M10 18v3"/><path d="M14 17.75V21"/><path d="M7 18a6 6 0 0 0 3.84-10.61"/></svg>""");

    public static SvgDocument Compass { get; } = SvgDocument.Parse(
        """<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round"><circle cx="12" cy="12" r="10"/><polygon points="16.24 7.76 14.12 14.12 7.76 16.24 9.88 9.88 16.24 7.76"/></svg>""");

    public static SvgDocument Flame { get; } = SvgDocument.Parse(
        """<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round"><path d="M8.5 14.5A2.5 2.5 0 0 0 11 12c0-1.38-.5-2-1-3-1.072-2.143-.224-4.054 2-6 .5 2.5 2 4.9 4 6.5 2 1.6 3 3.5 3 5.5a7 7 0 1 1-14 0c0-1.153.433-2.294 1-3a2.5 2.5 0 0 0 2.5 2.5z"/></svg>""");

    public static SvgDocument Upload { get; } = SvgDocument.Parse(
        """<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round"><path d="M21 15v4a2 2 0 0 1-2 2H5a2 2 0 0 1-2-2v-4"/><polyline points="17 8 12 3 7 8"/><line x1="12" x2="12" y1="3" y2="15"/></svg>""");

    public static SvgDocument StopSquare { get; } = SvgDocument.Parse(
        """<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round"><rect width="14" height="14" x="5" y="5" rx="2"/></svg>""");

    public static SvgDocument? ResolveAvatarIcon(string? iconName)
    {
        var key = (iconName ?? string.Empty).Trim();
        if (key.Length == 0)
        {
            return null;
        }

        if (key.StartsWith("lucide:", StringComparison.OrdinalIgnoreCase))
        {
            key = key["lucide:".Length..];
        }

        return key.ToLowerInvariant() switch
        {
            "bot" => Bot,
            "sparkles" => ArcIcons.Sparkles,
            "cat" => Cat,
            "dog" => Dog,
            "bird" => Bird,
            "bug" => ArcIcons.Bug,
            "cpu" => ArcIcons.Cpu,
            "terminal" => ArcIcons.Terminal,
            "shield" => ArcIcons.Shield,
            "compass" => Compass,
            "flame" => Flame,
            "gitpullrequest" or "git-pull-request" => GitPullRequest,
            "activity" => ArcIcons.Activity,
            "calendarclock" or "calendar-clock" => CalendarClock,
            _ => null,
        };
    }

    public static SvgDocument ResolveChannelIcon(string? iconName)
    {
        var key = (iconName ?? string.Empty).Trim();
        if (key.StartsWith("lucide:", StringComparison.OrdinalIgnoreCase))
        {
            key = key["lucide:".Length..];
        }

        return key.ToLowerInvariant() switch
        {
            "message-circle" or "wechat-clawbot" or "wechat" => MessageCircle,
            "feather" or "feishu" or "lark" => Feather,
            "message-square-dot" or "dingtalk" => MessageSquareDot,
            "building-2" or "wecom" => Building2,
            "bot" or "qqbot" or "qq" => Bot,
            "send" or "telegram" => ArcIcons.Send,
            "gamepad-2" or "discord" => Gamepad2,
            "hash" or "slack" => ArcIcons.Hash,
            "cable" or "bridge" => Cable,
            "message-square" => ArcIcons.MessageSquare,
            _ => Radio,
        };
    }
}

/// <summary>Authentication input field metadata declared by a messaging channel plugin.</summary>
public sealed record AwChannelAuthField(
    string Key,
    string Label,
    bool IsSecret = false,
    string? Placeholder = null,
    string? Help = null,
    string? HelpUrl = null);

/// <summary>Messaging channel provider descriptor rendered in the Channel Setup Wizard.</summary>
public sealed record AwChannelProviderOption(
    string Id,
    string Title,
    string Description,
    string AuthKind,
    string IconName,
    IReadOnlyList<AwChannelAuthField> AuthFields,
    bool IsBuiltIn = true);

/// <summary>Recursive directory tree node displayed in the Bot right panel Files tab.</summary>
public sealed record AwBotFileTreeNode(
    string Name,
    string FullPath,
    string RelativePath,
    bool IsDirectory,
    int Depth,
    IReadOnlyList<AwBotFileTreeNode> Children);

/// <summary>Authorized root directory entry granted to a local or remote Bot.</summary>
public sealed record AwBotAuthorizedRoot(string Path, string Scope, bool ReadOnly, bool Exists);

/// <summary>IM messaging channel binding summary displayed in Bot Channels &amp; #406 setup flows.</summary>
public sealed record AwBotChannelEntry(
    string Id,
    string Platform,
    string DisplayName,
    string DeliveryMode,
    string GroupPolicy,
    string PermissionMode,
    bool IsConnected,
    bool IsRemoteHost,
    string StatusText);

/// <summary>Multi-bot group room summary.</summary>
public sealed record AwBotGroupEntry(
    string Id,
    string Name,
    string HostDeviceKey,
    IReadOnlyList<string> MemberBotIds,
    string SharedDirectory,
    int PendingApprovals);

/// <summary>One message bubble rendered in Bot or Group conversation views.</summary>
public sealed record AwBotMessageItem(
    string Id,
    string SenderName,
    string Role,
    string Content,
    string Timestamp);

/// <summary>Workspace file entry displayed in the Bot right panel Files tab.</summary>
public sealed record AwBotWorkspaceFileEntry(
    string Name,
    string FullPath,
    string Kind,
    bool Exists);

/// <summary>Selected Bot avatar appearance (color, Lucide icon, and optional custom image).</summary>
public sealed record AwBotAvatarChoice(string Color, string? Icon, string? Image);

/// <summary>Portable Bot export/import bundle backed by <see cref="BotShareCodec"/>.</summary>
public sealed record BotShareBundle(
    BotSharePayload Payload,
    string ShareUri,
    string Json,
    IReadOnlyList<string> SecurityFindings,
    int SoulLineCount,
    int SkillCount,
    int ScheduleCount,
    int ConnectorCount,
    bool HasMemory);

/// <summary>Result of verifying channel credentials against a live channel plugin.</summary>
public sealed record AwChannelVerifyResult(
    bool Ok,
    string? AccountId = null,
    string? DisplayName = null,
    string? Error = null);

/// <summary>Result of starting a QR login flow against a channel plugin.</summary>
public sealed record AwChannelQrSession(
    string SessionId,
    string QrUrl,
    int ExpiresInSec,
    string? Error = null);

/// <summary>Result of polling a live QR login session.</summary>
public sealed record AwChannelQrPollResult(
    string State,
    string? AccountId = null,
    string? DisplayName = null,
    string? Message = null,
    IReadOnlyDictionary<string, string>? Credentials = null,
    ChannelIdentity? Owner = null);

/// <summary>Result returned after persisting a new Bot messaging channel and issuing its pairing code.</summary>
public sealed record AwCreatedChannelResult(
    AwBotChannelEntry Entry,
    string PairingCode,
    string? PairingDeepLink,
    bool IsPaired);

/// <summary>
/// Compatibility shim retained for legacy test callers; returns empty collections so no fake demo Bots,
/// Groups, Channels, or Authorized Roots are ever fabricated in production or preview UI.
/// </summary>
public static class AwBotSampleData
{
    public static List<BotDefinition> CreateDefaultBots() => [];

    public static List<AwBotGroupEntry> CreateDefaultGroups() => [];

    public static List<AwBotChannelEntry> CreateDefaultChannels() => [];

    public static List<AwBotAuthorizedRoot> CreateDefaultAuthorizedRoots() => [];
}

/// <summary>Shared localization, avatar, and status formatting helpers for AwAUI Bots views.</summary>
public static class AwBotUiHelpers
{
    public const string DefaultAvatarColor = "#5B5BD6";

    public static bool IsZh =>
        AppLangResources.CurrentLanguage.StartsWith("zh", StringComparison.OrdinalIgnoreCase);

    public static string L(AppLangResourceKind key) => AppLangResources.Get(key);

    public static string Format(AppLangResourceKind key, params object[] args) =>
        string.Format(CultureInfo.CurrentCulture, AppLangResources.Get(key), args);

    public static string GetInitial(string? name, string fallback = "B")
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return fallback;
        }

        var trimmed = name.Trim();
        return trimmed.Length > 0 ? trimmed[..1].ToUpperInvariant() : fallback;
    }

    public static string NormalizeColor(string? color) =>
        string.IsNullOrWhiteSpace(color) ? DefaultAvatarColor : color.Trim();

    public static bool IsRemote(BotDefinition? bot) =>
        bot is not null && !string.Equals(bot.HostDeviceKey, "local", StringComparison.Ordinal);

    public static string FormatHostLabel(string? hostDeviceKey)
    {
        if (string.IsNullOrWhiteSpace(hostDeviceKey) || string.Equals(hostDeviceKey, "local", StringComparison.Ordinal))
        {
            return L(AppLangResourceKind.DeviceSectionLocal);
        }

        var colon = hostDeviceKey.IndexOf(':');
        return colon >= 0 && colon + 1 < hostDeviceKey.Length
            ? hostDeviceKey[(colon + 1)..]
            : hostDeviceKey;
    }

    public static string GetBotStatusKind(BotDefinition bot)
    {
        if (bot.IsPaused)
        {
            return "paused";
        }

        if (bot.Chats.Any(c => c.Status == BotChatStatus.Working))
        {
            return "running";
        }

        if (IsRemote(bot))
        {
            return "remote";
        }

        return "idle";
    }

    public static string FormatBotStatusSubtitle(BotDefinition bot)
    {
        var status = bot.IsPaused
            ? L(AppLangResourceKind.BotStatusPaused)
            : bot.Chats.Any(c => c.Status == BotChatStatus.Working)
                ? L(AppLangResourceKind.BotStatusWorking)
                : L(AppLangResourceKind.BotStatusIdle);

        if (IsRemote(bot))
        {
            return $"{status} · {FormatHostLabel(bot.HostDeviceKey)}";
        }

        if (!bot.IsPaused && bot.LookAroundEnabled)
        {
            return IsZh
                ? $"{status} · {L(AppLangResourceKind.BotSettingsLookAround)} ({bot.LookAroundIntervalHours}h)"
                : $"{status} · {L(AppLangResourceKind.BotSettingsLookAround)} ({bot.LookAroundIntervalHours}h)";
        }

        return $"{status} · {L(AppLangResourceKind.DeviceSectionLocal)}";
    }

    public static string FormatWorkItemStatus(BotWorkItemStatus status) => status switch
    {
        BotWorkItemStatus.Planned => L(AppLangResourceKind.BotWorkItemStatusPlanned),
        BotWorkItemStatus.Working => L(AppLangResourceKind.BotWorkItemStatusWorking),
        BotWorkItemStatus.NeedsYou => L(AppLangResourceKind.BotWorkItemStatusNeedsYou),
        BotWorkItemStatus.Done => L(AppLangResourceKind.BotWorkItemStatusDone),
        BotWorkItemStatus.Canceled => L(AppLangResourceKind.BotWorkItemStatusCanceled),
        _ => status.ToString(),
    };

    public static string FormatPermissionMode(string? mode) => mode switch
    {
        "ask" => L(AppLangResourceKind.BotSettingsPermissionAsk),
        "read_only" => L(AppLangResourceKind.BotSettingsPermissionReadOnly),
        "auto" => L(AppLangResourceKind.BotSettingsPermissionAuto),
        _ => L(AppLangResourceKind.BotSettingsPermissionSameAsChat),
    };

    public static string FormatRelativeTime(DateTimeOffset timestamp)
    {
        var delta = DateTimeOffset.UtcNow - timestamp;
        if (delta.TotalMinutes < 1)
        {
            return IsZh ? "刚刚" : "now";
        }

        if (delta.TotalHours < 1)
        {
            var mins = Math.Max(1, (int)delta.TotalMinutes);
            return $"{mins}m";
        }

        if (delta.TotalDays < 1)
        {
            var hrs = Math.Max(1, (int)delta.TotalHours);
            return $"{hrs}h";
        }

        return timestamp.LocalDateTime.ToString("MM-dd", CultureInfo.InvariantCulture);
    }

    private static readonly string[] CoreBotFiles = ["SOUL.md", "MEMORY.md", "BOT.md", "AGENTS.md"];

    private static readonly HashSet<string> SkippedTreeDirectories = new(StringComparer.OrdinalIgnoreCase)
    {
        "node_modules",
        ".git",
        "x-browser-profile",
    };

    private static readonly HashSet<string> SkippedTreeFiles = new(StringComparer.OrdinalIgnoreCase)
    {
        ".DS_Store",
        "Thumbs.db",
    };

    private static readonly string[] OfficialChannelOrder =
    [
        "wechat-clawbot",
        "feishu",
        "dingtalk",
        "wecom",
        "qqbot",
        "telegram",
        "discord",
        "slack",
        "bridge",
    ];

    public static string FormatChannelStatus(string? status, bool isConnected = true)
    {
        var normalized = (status ?? string.Empty).Trim();
        if (normalized.Length == 0)
        {
            return isConnected
                ? L(AppLangResourceKind.BotChannelStateOnline)
                : (IsZh ? "已停用" : "Disabled");
        }

        return normalized.ToLowerInvariant() switch
        {
            "enabled" => L(AppLangResourceKind.BotSettingsEnabled),
            "disabled" => IsZh ? "已停用" : "Disabled",
            "online" => L(AppLangResourceKind.BotChannelStateOnline),
            "connected" => L(AppLangResourceKind.BotConnectorConnected),
            "connecting" => L(AppLangResourceKind.BotChannelStateConnecting),
            "needslogin" or "needs_login" or "needs sign-in" => L(AppLangResourceKind.BotChannelStateNeedsLogin),
            "conflict" => L(AppLangResourceKind.BotChannelStateConflict),
            "error" => L(AppLangResourceKind.BotChannelStateError),
            "paused" => L(AppLangResourceKind.BotChannelStatePaused),
            "deviceoffline" or "device_offline" or "device offline" => L(AppLangResourceKind.BotChannelStateDeviceOffline),
            "offline" => IsZh ? "已离线" : "Offline",
            _ => normalized,
        };
    }

    public static string FormatChannelPlatformTitle(string? platform)
    {
        var key = (platform ?? string.Empty).Trim().ToLowerInvariant();
        if (key.Contains('/'))
        {
            key = key[(key.LastIndexOf('/') + 1)..];
        }

        return key switch
        {
            "wechat-clawbot" or "wechat" => IsZh ? "微信 ClawBot" : "WeChat ClawBot",
            "feishu" or "lark" => IsZh ? "飞书" : "Feishu",
            "dingtalk" => IsZh ? "钉钉" : "DingTalk",
            "wecom" => IsZh ? "企业微信" : "WeCom",
            "qqbot" or "qq" => IsZh ? "QQ 机器人" : "QQ Bot",
            "telegram" => "Telegram",
            "discord" => "Discord",
            "slack" => "Slack",
            "bridge" => IsZh ? "本机桥接" : "Local Bridge",
            _ => string.IsNullOrWhiteSpace(platform) ? (IsZh ? "频道" : "Channel") : platform.Trim(),
        };
    }

    public static string ResolveChannelIconName(string? platform)
    {
        var key = (platform ?? string.Empty).Trim().ToLowerInvariant();
        if (key.Contains('/'))
        {
            key = key[(key.LastIndexOf('/') + 1)..];
        }

        return key switch
        {
            "wechat-clawbot" or "wechat" => "lucide:message-circle",
            "feishu" or "lark" => "lucide:feather",
            "dingtalk" => "lucide:message-square-dot",
            "wecom" => "lucide:building-2",
            "qqbot" or "qq" => "lucide:bot",
            "telegram" => "lucide:send",
            "discord" => "lucide:gamepad-2",
            "slack" => "lucide:hash",
            "bridge" => "lucide:cable",
            _ => "lucide:radio",
        };
    }

    public static string FormatAuthKindBadge(string? authKind) => (authKind ?? string.Empty).Trim().ToLowerInvariant() switch
    {
        "qr" => IsZh ? "扫码登录" : "QR Scan",
        "form" => IsZh ? "表单配置" : "Form Setup",
        _ => string.IsNullOrWhiteSpace(authKind) ? (IsZh ? "表单配置" : "Form Setup") : authKind.Trim(),
    };

    public static string FormatDeliveryMode(string? mode) => (mode ?? string.Empty).Trim().ToLowerInvariant() switch
    {
        "auto" => IsZh ? "自动" : "Auto",
        "stream_edit" or "edit" => IsZh ? "流式编辑" : "Stream Edit",
        "native" => IsZh ? "原生流式" : "Native Stream",
        "draft" => IsZh ? "草稿流式" : "Draft Stream",
        "block" or "blocks" => IsZh ? "分段回复" : "Block Reply",
        "final_only" or "none" or "final" => IsZh ? "完成后发送" : "Final Only",
        _ => string.IsNullOrWhiteSpace(mode) ? (IsZh ? "流式编辑" : "Stream Edit") : mode.Trim(),
    };

    public static string FormatWorkItemPriority(BotWorkItemPriority priority) => priority switch
    {
        BotWorkItemPriority.High => IsZh ? "高" : "High",
        BotWorkItemPriority.Low => IsZh ? "低" : "Low",
        _ => IsZh ? "普通" : "Normal",
    };

    public static string FormatWhoCanAsk(string? scope) => (scope ?? string.Empty).Trim().ToLowerInvariant() switch
    {
        "anyone" => L(AppLangResourceKind.BotSettingsWhoAnyone),
        "members" => L(AppLangResourceKind.BotSettingsWhoMembers),
        _ => L(AppLangResourceKind.BotSettingsWhoOnlyYou),
    };

    public static string FormatGroupPolicy(string? policy) => (policy ?? string.Empty).Trim().ToLowerInvariant() switch
    {
        "mention_only" or "mention" => L(AppLangResourceKind.BotChannelDetailGroupPolicyMention),
        "all_messages" or "all" => L(AppLangResourceKind.BotChannelDetailGroupPolicyAll),
        "off" or "disabled" => L(AppLangResourceKind.BotChannelDetailGroupPolicyOff),
        _ => string.IsNullOrWhiteSpace(policy) ? L(AppLangResourceKind.BotChannelDetailGroupPolicyMention) : policy.Trim(),
    };

    public static IReadOnlyList<AwChannelProviderOption> BuildChannelProviders(PluginManager? manager = null)
    {
        var language = AppLangResources.CurrentLanguage;
        var discovered = new List<AwChannelProviderOption>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        if (manager is not null)
        {
            CollectFromHosts(manager.Hosts, language, discovered, seen);
            if (AwAppHost.TryGetExisting<AwPluginRuntimeHost>() is { } runtimeHost
                && ReferenceEquals(runtimeHost.Manager, manager))
            {
                CollectFromCatalog(runtimeHost.Catalog.Packages, language, discovered, seen);
            }
        }
        else if (AwAppHost.TryGetExisting<AwPluginRuntimeHost>() is { } runtimeHost)
        {
            CollectFromHosts(runtimeHost.Manager.Hosts, language, discovered, seen);
            CollectFromCatalog(runtimeHost.Catalog.Packages, language, discovered, seen);
        }

        if (discovered.Count > 0)
        {
            discovered.Sort(CompareChannelProviders);
            return discovered;
        }

        return BuildOfficialFallbackChannelProviders();
    }

    private static void CollectFromHosts(
        IReadOnlyCollection<PluginHost> hosts,
        string language,
        List<AwChannelProviderOption> target,
        HashSet<string> seen)
    {
        foreach (var host in hosts)
        {
            var isBuiltIn = host.Package.Source == PluginSource.Builtin;
            foreach (var channel in host.Manifest.Contributes.Channels)
            {
                if (seen.Add(channel.Id))
                {
                    target.Add(MapChannelContribution(channel, language, isBuiltIn));
                }
            }
        }
    }

    private static void CollectFromCatalog(
        IReadOnlyList<PluginPackage> packages,
        string language,
        List<AwChannelProviderOption> target,
        HashSet<string> seen)
    {
        foreach (var pkg in packages)
        {
            if (pkg.Manifest is null
                || pkg.Status is PluginStatus.Shadowed or PluginStatus.Invalid or PluginStatus.Incompatible)
            {
                continue;
            }

            var isBuiltIn = pkg.Source == PluginSource.Builtin;
            foreach (var channel in pkg.Manifest.Contributes.Channels)
            {
                if (seen.Add(channel.Id))
                {
                    target.Add(MapChannelContribution(channel, language, isBuiltIn));
                }
            }
        }
    }

    private static AwChannelProviderOption MapChannelContribution(ChannelContribution channel, string language, bool isBuiltIn)
    {
        var title = channel.Localized.Pick(language, "title") ?? channel.Title;
        var description = channel.Localized.Pick(language, "description") ?? channel.Description ?? string.Empty;
        var fields = new List<AwChannelAuthField>(channel.Auth.Fields.Count);
        foreach (var f in channel.Auth.Fields)
        {
            var label = f.Localized.Pick(language, "label") ?? f.Label;
            var placeholder = f.Localized.Pick(language, "placeholder") ?? f.Placeholder;
            var help = f.Localized.Pick(language, "help") ?? f.Help;
            var isSecret = string.Equals(f.Type, "secret", StringComparison.OrdinalIgnoreCase);
            fields.Add(new AwChannelAuthField(f.Key, label, isSecret, placeholder, help, f.HelpUrl));
        }

        return new AwChannelProviderOption(
            Id: channel.Id,
            Title: title,
            Description: description,
            AuthKind: string.IsNullOrWhiteSpace(channel.Auth.Kind) ? "form" : channel.Auth.Kind,
            IconName: string.IsNullOrWhiteSpace(channel.Icon) ? ResolveChannelIconName(channel.Id) : channel.Icon,
            AuthFields: fields,
            IsBuiltIn: isBuiltIn);
    }

    private static int CompareChannelProviders(AwChannelProviderOption a, AwChannelProviderOption b)
    {
        var ia = Array.FindIndex(OfficialChannelOrder, id => string.Equals(id, a.Id, StringComparison.OrdinalIgnoreCase));
        var ib = Array.FindIndex(OfficialChannelOrder, id => string.Equals(id, b.Id, StringComparison.OrdinalIgnoreCase));
        if (ia >= 0 && ib >= 0)
        {
            return ia.CompareTo(ib);
        }

        if (ia >= 0)
        {
            return -1;
        }

        if (ib >= 0)
        {
            return 1;
        }

        return string.Compare(a.Title, b.Title, StringComparison.OrdinalIgnoreCase);
    }

    private static IReadOnlyList<AwChannelProviderOption> BuildOfficialFallbackChannelProviders()
    {
        var zh = IsZh;
        return
        [
            new AwChannelProviderOption(
                Id: "wechat-clawbot",
                Title: zh ? "微信 ClawBot" : "WeChat ClawBot",
                Description: zh
                    ? "通过微信扫码登录 ClawBot 接入私聊对话，支持分段回复、输入中提示、文字审批与加密文件收发。"
                    : "Connect your Bot to WeChat via QR code scan (DM only, block streaming, text approvals).",
                AuthKind: "qr",
                IconName: "lucide:message-circle",
                AuthFields: []),
            new AwChannelProviderOption(
                Id: "feishu",
                Title: zh ? "飞书" : "Feishu",
                Description: zh
                    ? "通过飞书开放平台自建应用长连接接入 Bot，支持 CardKit 2.0 原生流式卡片与按钮审批。"
                    : "Connect your Bot to Feishu / Lark via App ID & App Secret.",
                AuthKind: "form",
                IconName: "lucide:feather",
                AuthFields:
                [
                    new AwChannelAuthField(
                        Key: "appId",
                        Label: "App ID",
                        IsSecret: false,
                        Placeholder: "cli_a1b2c3d4e5f6...",
                        Help: zh
                            ? "在飞书开放平台创建自建应用，开启机器人能力与长连接订阅，然后复制 App ID。"
                            : "Create a custom app in Feishu Open Platform, enable Bot & WebSocket long connection, and copy its App ID.",
                        HelpUrl: "https://open.feishu.cn/app"),
                    new AwChannelAuthField(
                        Key: "appSecret",
                        Label: "App Secret",
                        IsSecret: true,
                        Placeholder: "App Secret",
                        Help: zh
                            ? "在飞书开发者后台「凭证与基础信息」页复制 App Secret。"
                            : "Copy the App Secret from Credentials & Basic Info in the Feishu developer console.",
                        HelpUrl: "https://open.feishu.cn/app"),
                ]),
            new AwChannelProviderOption(
                Id: "dingtalk",
                Title: zh ? "钉钉" : "DingTalk",
                Description: zh
                    ? "通过钉钉 Stream 长连接接入 Bot，支持 AI 卡片原生流式、互动审批与文件收发。"
                    : "Connect your Bot to DingTalk via Stream Mode with AI Card streaming and interactive card approvals.",
                AuthKind: "form",
                IconName: "lucide:message-square-dot",
                AuthFields:
                [
                    new AwChannelAuthField(
                        Key: "clientId",
                        Label: zh ? "Client ID（AppKey）" : "Client ID (AppKey)",
                        IsSecret: false,
                        Placeholder: "dingxxxxxxxxxxxx",
                        Help: zh
                            ? "在钉钉开放平台创建企业内部应用，开启机器人（Stream 模式）并开通 Card.Instance.Write 与 Card.Streaming.Write 权限，复制 Client ID。"
                            : "Create an enterprise app in DingTalk Open Platform, enable Robot (Stream Mode), grant Card.Instance.Write & Card.Streaming.Write, and copy Client ID.",
                        HelpUrl: "https://open-dev.dingtalk.com/"),
                    new AwChannelAuthField(
                        Key: "clientSecret",
                        Label: zh ? "Client Secret（AppSecret）" : "Client Secret (AppSecret)",
                        IsSecret: true,
                        Placeholder: "Client Secret",
                        Help: zh
                            ? "在钉钉开放平台「凭证与基础信息」页复制 Client Secret。"
                            : "Copy the Client Secret from Credentials & Basic Info in DingTalk Open Platform.",
                        HelpUrl: "https://open-dev.dingtalk.com/"),
                ]),
            new AwChannelProviderOption(
                Id: "wecom",
                Title: zh ? "企业微信" : "WeCom",
                Description: zh
                    ? "通过企业微信智能机器人长连接接入 Bot，支持原生流式回复、模板卡片审批与加密媒体收发。"
                    : "Connect your Bot to WeCom Intelligent Bot via WebSocket long connection.",
                AuthKind: "form",
                IconName: "lucide:building-2",
                AuthFields:
                [
                    new AwChannelAuthField(
                        Key: "botId",
                        Label: "Bot ID",
                        IsSecret: false,
                        Placeholder: "aib_xxxxxxxxxxxx",
                        Help: zh
                            ? "在企业微信管理后台创建智能机器人，选择「长连接模式」，复制 Bot ID。"
                            : "Create an Intelligent Bot in WeCom Admin Console, choose Long Connection mode, and copy the Bot ID.",
                        HelpUrl: "https://developer.work.weixin.qq.com/"),
                    new AwChannelAuthField(
                        Key: "secret",
                        Label: "Secret",
                        IsSecret: true,
                        Placeholder: "Bot Secret",
                        Help: zh
                            ? "复制企业微信智能机器人的长连接 Secret。"
                            : "Copy the Long Connection Secret of your WeCom Intelligent Bot.",
                        HelpUrl: "https://developer.work.weixin.qq.com/"),
                ]),
            new AwChannelProviderOption(
                Id: "qqbot",
                Title: zh ? "QQ 机器人" : "QQ Bot",
                Description: zh
                    ? "通过 QQ 开放平台 WebSocket 网关接入 Bot，支持私聊原生流式回复与群 @ 对话。"
                    : "Connect your Bot to QQ via AppID & AppSecret over official WebSocket gateway.",
                AuthKind: "form",
                IconName: "lucide:bot",
                AuthFields:
                [
                    new AwChannelAuthField(
                        Key: "appId",
                        Label: "AppID",
                        IsSecret: false,
                        Placeholder: "102000000",
                        Help: zh
                            ? "在 QQ 开放平台机器人管理页复制 AppID。"
                            : "Copy the Bot AppID from QQ Open Platform.",
                        HelpUrl: "https://q.qq.com/"),
                    new AwChannelAuthField(
                        Key: "clientSecret",
                        Label: "AppSecret",
                        IsSecret: true,
                        Placeholder: "AppSecret",
                        Help: zh
                            ? "在 QQ 开放平台复制机器人 AppSecret。"
                            : "Copy the Bot AppSecret from QQ Open Platform.",
                        HelpUrl: "https://q.qq.com/"),
                ]),
            new AwChannelProviderOption(
                Id: "telegram",
                Title: "Telegram",
                Description: zh
                    ? "通过 @BotFather Token 将 Bot 接入 Telegram。"
                    : "Connect your Bot to Telegram via BotFather token.",
                AuthKind: "form",
                IconName: "lucide:send",
                AuthFields:
                [
                    new AwChannelAuthField(
                        Key: "token",
                        Label: "Bot Token",
                        IsSecret: true,
                        Placeholder: "123456789:AA...",
                        Help: zh
                            ? "在 Telegram 中联系 @BotFather 发送 /newbot 创建机器人，并粘贴 HTTP API Token。"
                            : "Message @BotFather on Telegram, run /newbot, and paste the HTTP API token here.",
                        HelpUrl: "https://t.me/BotFather"),
                ]),
            new AwChannelProviderOption(
                Id: "discord",
                Title: "Discord",
                Description: zh
                    ? "通过 Discord Gateway v10 接入 Bot，支持编辑流式回复、组件按钮审批与文件收发。"
                    : "Connect your Bot to Discord via Gateway v10 (enable MESSAGE CONTENT intent for server channels).",
                AuthKind: "form",
                IconName: "lucide:gamepad-2",
                AuthFields:
                [
                    new AwChannelAuthField(
                        Key: "token",
                        Label: "Bot Token",
                        IsSecret: true,
                        Placeholder: "MTIzNDU2Nzg5MDEyMzQ1Njc4.XXXXXX...",
                        Help: zh
                            ? "在 Discord Developer Portal 创建应用，开启 Bot 与 MESSAGE CONTENT 权限意图后粘贴 Bot Token。"
                            : "Create a Discord Application, enable Bot + MESSAGE CONTENT Intent, and paste the Bot Token.",
                        HelpUrl: "https://discord.com/developers/applications"),
                ]),
            new AwChannelProviderOption(
                Id: "slack",
                Title: "Slack",
                Description: zh
                    ? "通过 Socket Mode 接入 Slack，支持话题原生增量流式回复、Block Kit 审批按钮与文件收发。"
                    : "Connect your Bot to Slack via Socket Mode (App Token + Bot Token) with native thread streaming.",
                AuthKind: "form",
                IconName: "lucide:hash",
                AuthFields:
                [
                    new AwChannelAuthField(
                        Key: "appToken",
                        Label: zh ? "App-Level Token（xapp-…）" : "App-Level Token (xapp-…)",
                        IsSecret: true,
                        Placeholder: "xapp-1-...",
                        Help: zh
                            ? "在 Slack 应用设置中开启 Socket Mode，生成具备 connections:write 权限的 App-Level Token。"
                            : "Enable Socket Mode in your Slack App settings and generate an App-Level Token with connections:write scope.",
                        HelpUrl: "https://api.slack.com/apps"),
                    new AwChannelAuthField(
                        Key: "botToken",
                        Label: zh ? "Bot User OAuth Token（xoxb-…）" : "Bot User OAuth Token (xoxb-…)",
                        IsSecret: true,
                        Placeholder: "xoxb-...",
                        Help: zh
                            ? "将应用安装到工作区并复制 Bot User OAuth Token（需 chat:write、app_mentions:read、im:history、files:write）。"
                            : "Install the app to your workspace and copy the Bot User OAuth Token (chat:write, app_mentions:read, im:history, files:write).",
                        HelpUrl: "https://api.slack.com/apps"),
                ]),
            new AwChannelProviderOption(
                Id: "bridge",
                Title: zh ? "本机桥接" : "Local Bridge",
                Description: zh
                    ? "允许外部进程（Node/Python/Go）通过本机 ws://127.0.0.1 接入任意自定义平台。"
                    : "Attach an external local process (Node/Python/Go) via ws://127.0.0.1:<port>/channels/bridge.",
                AuthKind: "form",
                IconName: "lucide:cable",
                AuthFields:
                [
                    new AwChannelAuthField(
                        Key: "bridgeName",
                        Label: zh ? "桥接适配器名称" : "Bridge Name",
                        IsSecret: false,
                        Placeholder: "my-custom-adapter",
                        Help: zh
                            ? "外部桥接进程（Node/Python/Go 等）的标识名称。接入后使用宿主分配的本机 WebSocket 地址与令牌连接。"
                            : "Name for your external bridge adapter. After adding, use the host's loopback WebSocket URL and token to connect.",
                        HelpUrl: null),
                ]),
        ];
    }

    public static IReadOnlyList<AwBotFileTreeNode> BuildBotFileTree(
        BotDefinition bot,
        string? homeRoot = null,
        int maxDepth = 4,
        int maxEntriesPerDir = 200)
    {
        var baseDir = !string.IsNullOrWhiteSpace(homeRoot)
            ? homeRoot!
            : !string.IsNullOrWhiteSpace(bot.WorkingDirectory)
                ? bot.WorkingDirectory!
                : bot.Slug;

        if (string.IsNullOrWhiteSpace(baseDir) || !Directory.Exists(baseDir))
        {
            var placeholders = new List<AwBotFileTreeNode>(CoreBotFiles.Length);
            foreach (var fileName in CoreBotFiles)
            {
                placeholders.Add(new AwBotFileTreeNode(
                    Name: fileName,
                    FullPath: Path.Combine(baseDir, fileName),
                    RelativePath: fileName,
                    IsDirectory: false,
                    Depth: 0,
                    Children: []));
            }

            return placeholders;
        }

        return ScanDirectoryTree(baseDir, baseDir, depth: 0, maxDepth, maxEntriesPerDir);
    }

    private static IReadOnlyList<AwBotFileTreeNode> ScanDirectoryTree(
        string rootDir,
        string currentDir,
        int depth,
        int maxDepth,
        int maxEntriesPerDir)
    {
        var dirs = new List<string>();
        var files = new List<string>();

        try
        {
            foreach (var dir in Directory.EnumerateDirectories(currentDir))
            {
                var name = Path.GetFileName(dir);
                if (string.IsNullOrEmpty(name) || SkippedTreeDirectories.Contains(name))
                {
                    continue;
                }

                dirs.Add(dir);
            }

            foreach (var file in Directory.EnumerateFiles(currentDir))
            {
                var name = Path.GetFileName(file);
                if (string.IsNullOrEmpty(name) || SkippedTreeFiles.Contains(name))
                {
                    continue;
                }

                if (depth == 0
                    && (string.Equals(name, "bot.json", StringComparison.OrdinalIgnoreCase)
                        || string.Equals(name, ".octopus-authorized-roots.json", StringComparison.OrdinalIgnoreCase)))
                {
                    continue;
                }

                files.Add(file);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return [];
        }

        dirs.Sort(static (a, b) => string.Compare(Path.GetFileName(a), Path.GetFileName(b), StringComparison.OrdinalIgnoreCase));
        if (depth == 0)
        {
            files.Sort(CompareRootFiles);
        }
        else
        {
            files.Sort(static (a, b) => string.Compare(Path.GetFileName(a), Path.GetFileName(b), StringComparison.OrdinalIgnoreCase));
        }

        var nodes = new List<AwBotFileTreeNode>(Math.Min(maxEntriesPerDir, dirs.Count + files.Count));
        var remaining = maxEntriesPerDir;

        foreach (var dir in dirs)
        {
            if (remaining <= 0)
            {
                break;
            }

            var name = Path.GetFileName(dir);
            var relative = Path.GetRelativePath(rootDir, dir).Replace('\\', '/');
            var children = depth < maxDepth
                ? ScanDirectoryTree(rootDir, dir, depth + 1, maxDepth, maxEntriesPerDir)
                : [];
            nodes.Add(new AwBotFileTreeNode(name, dir, relative, IsDirectory: true, depth, children));
            remaining--;
        }

        foreach (var file in files)
        {
            if (remaining <= 0)
            {
                break;
            }

            var name = Path.GetFileName(file);
            var relative = Path.GetRelativePath(rootDir, file).Replace('\\', '/');
            nodes.Add(new AwBotFileTreeNode(name, file, relative, IsDirectory: false, depth, []));
            remaining--;
        }

        return nodes;
    }

    private static int CompareRootFiles(string a, string b)
    {
        var nameA = Path.GetFileName(a);
        var nameB = Path.GetFileName(b);
        var idxA = Array.FindIndex(CoreBotFiles, f => string.Equals(f, nameA, StringComparison.OrdinalIgnoreCase));
        var idxB = Array.FindIndex(CoreBotFiles, f => string.Equals(f, nameB, StringComparison.OrdinalIgnoreCase));
        if (idxA >= 0 && idxB >= 0)
        {
            return idxA.CompareTo(idxB);
        }

        if (idxA >= 0)
        {
            return -1;
        }

        if (idxB >= 0)
        {
            return 1;
        }

        return string.Compare(nameA, nameB, StringComparison.OrdinalIgnoreCase);
    }

    public static IReadOnlyList<AwBotFileTreeNode> FilterBotFileTree(
        IReadOnlyList<AwBotFileTreeNode> roots,
        string? query,
        int maxResults = 200)
    {
        if (string.IsNullOrWhiteSpace(query))
        {
            return roots;
        }

        var needle = query.Trim();
        var matches = new List<AwBotFileTreeNode>();
        Walk(roots, needle, maxResults, matches);
        return matches;

        static void Walk(
            IReadOnlyList<AwBotFileTreeNode> list,
            string q,
            int limit,
            List<AwBotFileTreeNode> acc)
        {
            foreach (var node in list)
            {
                if (acc.Count >= limit)
                {
                    return;
                }

                if (node.Name.Contains(q, StringComparison.OrdinalIgnoreCase)
                    || node.RelativePath.Contains(q, StringComparison.OrdinalIgnoreCase))
                {
                    acc.Add(node);
                }

                if (node.IsDirectory && node.Children.Count > 0)
                {
                    Walk(node.Children, q, limit, acc);
                }
            }
        }
    }

    public static IReadOnlyList<AwBotWorkspaceFileEntry> BuildBotWorkspaceFiles(BotDefinition bot, string? homeRoot = null)
    {
        var baseDir = !string.IsNullOrWhiteSpace(homeRoot)
            ? homeRoot!
            : !string.IsNullOrWhiteSpace(bot.WorkingDirectory)
                ? bot.WorkingDirectory!
                : bot.Slug;

        var entries = new List<AwBotWorkspaceFileEntry>();
        foreach (var fileName in CoreBotFiles)
        {
            var fullPath = Path.Combine(baseDir, fileName);
            var exists = !string.IsNullOrWhiteSpace(homeRoot) && File.Exists(fullPath);
            entries.Add(new AwBotWorkspaceFileEntry(fileName, fullPath, "core", exists));
        }

        if (!string.IsNullOrWhiteSpace(homeRoot) && Directory.Exists(homeRoot))
        {
            try
            {
                foreach (var path in Directory.EnumerateFiles(homeRoot).OrderBy(static p => p, StringComparer.OrdinalIgnoreCase).Take(20))
                {
                    var name = Path.GetFileName(path);
                    if (CoreBotFiles.Contains(name, StringComparer.OrdinalIgnoreCase)
                        || string.Equals(name, "bot.json", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    entries.Add(new AwBotWorkspaceFileEntry(name, path, "workspace", Exists: true));
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Ignore inaccessible workspace directory during UI projection.
            }
        }

        return entries;
    }
}
