using System.Text.Json;
using System.Text.RegularExpressions;
using Octopus.Core.Bots.Channels;
using Octopus.Core.Plugins;

namespace Octopus.Plugins.Manifests;

/// <summary>
/// Reads <c>contributes</c> (design/plugins/03-清单与生命周期.md §3). An invalid contribution is reported as an error and
/// left out; unknown contribution kinds are warnings, so a manifest written for a newer Octopus still loads.
/// </summary>
internal sealed class ContributionReader(string pluginId, string? packageDirectory)
{
    private static readonly string[] KnownKinds =
    [
        "themes", "iconThemes", "agents", "agentFeatures", "prompts", "agentPresets", "terminalProfiles", "terminalLinks",
        "keybindings", "menus", "configuration", "languages", "layoutPresets", "skills", "binaries",
        "commands", "views", "editors", "panels", "sidebarSections", "sidebarLayouts", "statusBar", "indicators",
        "usageProviders", "taskProviders", "statusProviders",
        "mcpTools", "mcpServers", "contextProviders", "launchContributors", "approvalHooks", "channels",
        "composerActions", "slashCommands", "timelineActions", "timelineCards", "slots",
    ];

    /// <summary>Named UI slots hosted by <c>&lt;plugins:PluginSlot /&gt;</c> across the workbench.</summary>
    private static readonly string[] KnownSlots =
    [
        "file.header.actions", "editor.banner", "diff.header.actions", "terminal.header.actions",
        "explorer.header.actions", "sidebar.footer", "composer.header", "composer.footer", "home.widgets",
    ];

    /// <summary>Menu locations (design/plugins/08-扩展点总览.md §2).</summary>
    private static readonly string[] MenuLocations =
    [
        "launcher", "toolbar", "explorer/context", "explorer/title", "search/context", "git/change/context", "git/title",
        "sidebar/item/context", "sidebar/project/context", "editor/title", "editor/context", "terminal/context", "emptyProject", "tab/context",
    ];

    private readonly HashSet<string> _ids = new(StringComparer.Ordinal);
    /// <summary>Commands a keybinding or menu of this plugin may name besides Octopus's own (<c>octopus.*</c>).</summary>
    private readonly HashSet<string> _commands = new(StringComparer.Ordinal);

    public PluginContributions Read(ManifestObject? block)
    {
        if (block is not { } c)
        {
            return PluginContributions.Empty;
        }
        c.WarnUnknown(KnownKinds);
        var commands = Each(c, "commands", item => new CommandContribution(
            item.String("id", true)!, item.String("title", true)!, item.String("icon"), item.String("category"), item.Localized()),
            "id", "title", "icon", "category", "localized");
        var views = Each(c, "views", ReadView, "id", "title", "icon", "launcher", "singleton", "restore", "renderer", "entry", "localized");
        _commands.UnionWith(commands.Select(command => command.Id));
        _commands.UnionWith(views.Select(view => $"{view.Id}.open"));
        var prompts = Each(c, "prompts", item => new PromptContribution(
            item.String("id", true)!, item.String("title", true)!, item.String("description"), item.String("text", true)!,
            item.Strings("agents"), item.Localized()),
            "id", "title", "description", "text", "agents", "localized");

        var result = new PluginContributions
        {
            Themes = Each(c, "themes", ReadTheme, "id", "label", "appearance", "path", "localized"),
            IconThemes = Each(c, "iconThemes", item => new IconThemeContribution(
                item.String("id", true)!, item.String("label", true)!, File(item, "path")!, item.Localized()),
                "id", "label", "path", "localized"),
            Agents = ReadAgentFiles(c),
            AgentFeatures = Each(c, "agentFeatures", item => new AgentFeaturesContribution(item.String("agent", true)!, File(item, "path")!),
                "agent", "path"),
            Prompts = prompts,
            AgentPresets = Each(c, "agentPresets", item => ReadPreset(item, prompts), "id", "title", "agent", "model", "effort", "prompt", "localized"),
            TerminalProfiles = Each(c, "terminalProfiles", ReadTerminalProfile, "id", "title", "icon", "command", "args", "env", "cwd", "localized"),
            TerminalLinks = Each(c, "terminalLinks", ReadTerminalLink, "pattern", "kind", "template"),
            Keybindings = Each(c, "keybindings", ReadKeybinding, "command", "mac", "other", "when"),
            Menus = ReadMenus(c),
            Configuration = ReadConfiguration(c),
            Languages = Each(c, "languages", item => new LanguageContribution(item.String("language", true)!, File(item, "path")!), "language", "path"),
            LayoutPresets = Each(c, "layoutPresets", ReadLayoutPreset,
                "id", "title", "description", "showActivityBar", "sidebarMode", "showRightPanel", "showStatusBar", "sidebarSections", "localized"),
            Skills = Each(c, "skills", ReadSkill, "id", "name", "description", "path", "localized"),
            Binaries = ReadBinaries(c),
            Commands = commands,
            Views = views,
            Editors = Each(c, "editors", ReadEditor, "id", "title", "icon", "selector", "priority", "access", "maxSize", "binary", "renderer", "entry", "localized"),
            Panels = Each(c, "panels", ReadPanel, "id", "title", "icon", "scope", "when", "order", "renderer", "entry", "localized"),
            SidebarSections = Named(c, "sidebarSections"),
            SidebarLayouts = Each(c, "sidebarLayouts", ReadSidebarLayout, "id", "title", "description", "icon", "hideActivityBar", "localized"),
            StatusBar = Each(c, "statusBar", ReadStatusBar, "id", "title", "icon", "alignment", "order", "localized"),
            Indicators = Named(c, "indicators"),
            UsageProviders = Each(c, "usageProviders", item => new UsageProviderContribution(item.String("id", true)!, item.String("agent", true)!), "id", "agent"),
            TaskProviders = Named(c, "taskProviders"),
            StatusProviders = Named(c, "statusProviders"),
            McpTools = Each(c, "mcpTools", ReadMcpTool, "id", "name", "description", "inputSchema", "agents", "when", "localized"),
            McpServers = Each(c, "mcpServers", ReadMcpServer, "id", "name", "transport", "command", "args", "env", "url", "headers", "agents", "when", "dynamic", "localized"),
            ContextProviders = Each(c, "contextProviders", ReadContextProvider, "id", "trigger", "title", "description", "icon", "localized"),
            LaunchContributors = Named(c, "launchContributors"),
            ApprovalHooks = Named(c, "approvalHooks"),
            Channels = ReadChannels(c),
            ComposerActions = Each(c, "composerActions", ReadComposerAction, "id", "title", "icon", "tooltip", "order", "localized"),
            SlashCommands = Each(c, "slashCommands", ReadSlashCommand, "id", "name", "title", "description", "icon", "localized"),
            TimelineActions = Each(c, "timelineActions", ReadTimelineAction, "id", "title", "icon", "tooltip", "role", "order", "localized"),
            TimelineCards = Each(c, "timelineCards", ReadTimelineCard, "id", "title", "icon", "role", "order", "localized"),
            Slots = Each(c, "slots", ReadSlot, "id", "slot", "when", "order", "localized"),
        };
        return result;
    }

    private static TimelineActionContribution ReadTimelineAction(ManifestObject item) =>
        new(
            item.String("id", true)!,
            item.String("title", true)!,
            item.String("icon"),
            item.String("tooltip"),
            ReadTimelineRole(item),
            (int)(item.Integer("order") ?? 100),
            item.Localized());

    private static TimelineCardContribution ReadTimelineCard(ManifestObject item) =>
        new(
            item.String("id", true)!,
            item.String("title", true)!,
            item.String("icon"),
            ReadTimelineRole(item),
            (int)(item.Integer("order") ?? 100),
            item.Localized());

    private static TimelineActionRole ReadTimelineRole(ManifestObject item)
    {
        var raw = item.String("role")?.Trim().ToLowerInvariant();
        return raw switch
        {
            null or "" or "assistant" => TimelineActionRole.Assistant,
            "user" => TimelineActionRole.User,
            "any" or "all" => TimelineActionRole.Any,
            _ => InvalidTimelineRole(item, raw),
        };
    }

    private static TimelineActionRole InvalidTimelineRole(ManifestObject item, string raw)
    {
        item.Log.Error(item.At("role"), $"\"{raw}\" must be \"assistant\", \"user\", or \"any\"");
        return TimelineActionRole.Assistant;
    }

    private static ComposerActionContribution ReadComposerAction(ManifestObject item) =>
        new(
            item.String("id", true)!,
            item.String("title", true)!,
            item.String("icon"),
            item.String("tooltip"),
            (int)(item.Integer("order") ?? 100),
            item.Localized());

    private static SlashCommandContribution ReadSlashCommand(ManifestObject item)
    {
        var id = item.String("id", true)!;
        var rawName = (item.String("name", true) ?? "").Trim().TrimStart('/');
        if (string.IsNullOrWhiteSpace(rawName) || rawName.Any(ch => !char.IsLetterOrDigit(ch) && ch is not ('-' or '_' or ':')))
        {
            item.Log.Error(item.At("name"), "must be a slash command name of letters, digits, '-', '_' or ':'");
        }
        return new SlashCommandContribution(
            id,
            rawName,
            item.String("title", true)!,
            item.String("description"),
            item.String("icon"),
            item.Localized());
    }

    /// <summary>Warns when a keybinding or menu entry names a command this plugin does not declare (it may belong to another plugin).</summary>
    private string? Command(ManifestObject item)
    {
        var command = item.String("command", required: true);
        if (command is not null && !_commands.Contains(command) && !command.StartsWith("octopus.", StringComparison.Ordinal))
        {
            item.Log.Warn(item.At("command"), $"\"{command}\" is not declared in this plugin's commands");
        }
        return command;
    }

    // ---------------------------------------------------------------- generic

    /// <summary>
    /// Reads every object of an array contribution. An item with any error is left out; an id is checked for the
    /// plugin prefix and for duplicates.
    /// </summary>
    private IReadOnlyList<T> Each<T>(ManifestObject c, string kind, Func<ManifestObject, T> read, params string[] known)
    {
        var list = new List<T>();
        foreach (var item in c.Objects(kind))
        {
            item.WarnUnknown(known);
            var before = ErrorCount(item);
            if (known.Contains("id") && item.Raw("id") is { ValueKind: JsonValueKind.String } id && !CheckId(item, id.GetString()!))
            {
                continue;
            }
            // Missing required fields come back as null and are logged as errors: such items are left out.
            var value = read(item);
            if (ErrorCount(item) == before)
            {
                list.Add(value);
            }
        }
        return list;
    }

    private static int ErrorCount(ManifestObject item) => item.Log.Issues.Count(i => i.Severity == IssueSeverity.Error);

    private IReadOnlyList<NamedContribution> Named(ManifestObject c, string kind) =>
        Each(c, kind, item => new NamedContribution(item.String("id", true)!, item.String("title"), item.String("icon"), item.Localized()),
            "id", "title", "icon", "localized");

    private PanelContribution ReadPanel(ManifestObject item)
    {
        var id = item.String("id", true)!;
        var title = item.String("title") ?? id;
        var scope = Choice(item, "scope", PanelScope.Device,
            ("project", PanelScope.Project), ("device", PanelScope.Device), ("global", PanelScope.Global));
        var order = (int)(item.Integer("order") ?? 100);
        var (renderer, entry) = ReadRenderer(item);
        return new PanelContribution(id, title, item.String("icon"), scope, item.String("when"), order, item.Localized(), renderer, entry);
    }

    private static SlotContribution ReadSlot(ManifestObject item)
    {
        var id = item.String("id", true)!;
        var slot = item.String("slot", true)?.Trim() ?? "";
        if (slot.Length > 0 && !KnownSlots.Contains(slot, StringComparer.Ordinal))
        {
            item.Log.Warn(item.At("slot"), $"\"{slot}\" is not a slot known to this version of Octopus");
        }
        var order = (int)(item.Integer("order") ?? 100);
        return new SlotContribution(id, slot, item.String("when"), order, item.Localized());
    }

    private (ViewRendererKind Renderer, string? Entry) ReadRenderer(ManifestObject item)
    {
        var renderer = Choice(item, "renderer", ViewRendererKind.Ui,
            ("ui", ViewRendererKind.Ui), ("webview", ViewRendererKind.Webview));
        if (renderer == ViewRendererKind.Webview)
        {
            var entry = File(item, "entry");
            if (entry is not null && (Path.IsPathRooted(entry) || entry.StartsWith('/') || entry.Contains('\\')
                || entry.Split('/').Any(seg => seg is ".." or "")))
            {
                item.Log.Error(item.At("entry"), $"\"{entry}\" must be a relative file path inside the plugin package");
                entry = null;
            }
            return (renderer, entry);
        }
        if (item.Has("entry"))
        {
            item.Log.Warn(item.At("entry"), "\"entry\" is only used when \"renderer\" is \"webview\"");
        }
        return (ViewRendererKind.Ui, null);
    }

    private static SidebarLayoutContribution ReadSidebarLayout(ManifestObject item)
    {
        var id = item.String("id", true)!;
        var title = item.String("title") ?? id;
        return new SidebarLayoutContribution(
            id, title, item.String("description"), item.String("icon"),
            item.Bool("hideActivityBar", fallback: true), item.Localized());
    }

    private static StatusBarContribution ReadStatusBar(ManifestObject item)
    {
        var id = item.String("id", true)!;
        var title = item.String("title") ?? id;
        var alignment = Choice(item, "alignment", StatusBarAlignment.Left,
            ("left", StatusBarAlignment.Left), ("right", StatusBarAlignment.Right));
        var order = (int)(item.Integer("order") ?? 100);
        return new StatusBarContribution(id, title, item.String("icon"), alignment, order, item.Localized());
    }

    private static LayoutPresetContribution ReadLayoutPreset(ManifestObject item)
    {
        var id = item.String("id", true)!;
        var title = item.String("title") ?? id;
        return new LayoutPresetContribution(
            id,
            title,
            item.String("description"),
            item.Bool("showActivityBar", fallback: true),
            item.String("sidebarMode") ?? Octopus.Core.Settings.SidebarLayoutModes.Classic,
            item.Bool("showRightPanel", fallback: false),
            item.Bool("showStatusBar", fallback: true),
            item.Strings("sidebarSections"),
            item.Localized());
    }

    private SkillContribution ReadSkill(ManifestObject item)
    {
        var id = item.String("id", true)!;
        var name = item.String("name") ?? id;
        var path = item.String("path", required: true);
        if (path is not null && packageDirectory is not null)
        {
            var full = Path.GetFullPath(Path.Combine(packageDirectory, path));
            var root = Path.GetFullPath(packageDirectory);
            if (!full.StartsWith(root, StringComparison.Ordinal))
            {
                item.Log.Error(item.At("path"), $"\"{path}\" escapes the plugin directory");
            }
            else if (!Directory.Exists(full) && !System.IO.File.Exists(full))
            {
                item.Log.Error(item.At("path"), $"skill path \"{path}\" was not found in the plugin package");
            }
        }
        return new SkillContribution(id, name, item.String("description"), path ?? "", item.Localized());
    }

    private static McpToolContribution ReadMcpTool(ManifestObject item)
    {
        var id = item.String("id", true)!;
        var name = item.String("name") ?? id.Replace('.', '_');
        var description = item.String("description") ?? "";
        var schemaJson = item.Raw("inputSchema") is { ValueKind: JsonValueKind.Object } schema ? schema.GetRawText() : null;
        return new McpToolContribution(id, name, description, schemaJson, item.Strings("agents"), item.String("when"), item.Localized());
    }

    private static McpServerContribution ReadMcpServer(ManifestObject item)
    {
        var id = item.String("id", true)!;
        var name = item.String("name", true)!;
        var transport = (item.String("transport") ?? "stdio").Trim().ToLowerInvariant();
        if (transport is not ("stdio" or "http" or "sse"))
        {
            item.Log.Error(item.At("transport"), $"\"{transport}\" must be \"stdio\", \"http\", or \"sse\"");
        }
        var dynamic = item.Bool("dynamic", fallback: false);
        var command = item.String("command");
        var url = item.String("url");
        if (!dynamic)
        {
            if (transport == "stdio" && string.IsNullOrWhiteSpace(command))
            {
                item.Log.Error(item.At("command"), "stdio MCP server requires \"command\" (or set \"dynamic\": true)");
            }
            else if (transport is "http" or "sse" && string.IsNullOrWhiteSpace(url))
            {
                item.Log.Error(item.At("url"), $"{transport} MCP server requires \"url\" (or set \"dynamic\": true)");
            }
        }
        return new McpServerContribution(
            id,
            name,
            transport,
            command,
            item.Strings("args"),
            item.StringMap("env"),
            url,
            item.StringMap("headers"),
            item.Strings("agents"),
            item.String("when"),
            dynamic,
            item.Localized());
    }

    private static ContextProviderContribution ReadContextProvider(ManifestObject item)
    {
        var id = item.String("id", true)!;
        var trigger = (item.String("trigger", true) ?? "").Trim().TrimStart('@');
        var title = item.String("title") ?? trigger;
        return new ContextProviderContribution(id, trigger, title, item.String("description"), item.String("icon"), item.Localized());
    }

    private IReadOnlyList<ChannelContribution> ReadChannels(ManifestObject c)
    {
        var list = new List<ChannelContribution>();
        foreach (var item in c.Objects("channels"))
        {
            item.WarnUnknown("id", "title", "icon", "description", "auth", "settings", "capabilities", "localized");
            var before = ErrorCount(item);
            var id = item.String("id", required: true);
            if (id is not null)
            {
                if (string.IsNullOrWhiteSpace(id))
                {
                    item.Log.Error(item.At("id"), "channel id must not be empty");
                    continue;
                }
                var qualified = id == pluginId || id.StartsWith(pluginId + ".", StringComparison.Ordinal)
                    ? id
                    : $"{pluginId}/{id}";
                if (!_ids.Add(qualified))
                {
                    item.Log.Error(item.At("id"), $"\"{id}\" is used by another contribution of this plugin");
                    continue;
                }
            }

            var title = item.String("title", required: true) ?? id ?? "";
            var auth = ReadChannelAuth(item);
            var settings = ReadChannelSettings(item);
            var caps = ReadChannelCapabilities(item.Object("capabilities"));
            if (ErrorCount(item) == before)
            {
                list.Add(new ChannelContribution(
                    id!,
                    title,
                    item.String("icon"),
                    item.String("description"),
                    auth,
                    settings,
                    caps,
                    item.Localized()));
            }
        }
        return list;
    }

    private static ChannelAuthContribution ReadChannelAuth(ManifestObject item)
    {
        if (item.Object("auth") is not { } auth)
        {
            return new ChannelAuthContribution("form", []);
        }
        auth.WarnUnknown("kind", "fields");
        var kind = (auth.String("kind") ?? "form").Trim().ToLowerInvariant();
        if (kind is not ("form" or "qr"))
        {
            auth.Log.Error(auth.At("kind"), $"\"{kind}\" must be \"form\" or \"qr\"");
            kind = "form";
        }
        var fields = new List<ChannelAuthFieldContribution>();
        foreach (var field in auth.Objects("fields"))
        {
            field.WarnUnknown("key", "type", "label", "placeholder", "help", "helpUrl", "localized");
            var before = ErrorCount(field);
            var key = field.String("key", required: true);
            var type = (field.String("type") ?? "string").Trim().ToLowerInvariant();
            if (type is not ("string" or "secret"))
            {
                field.Log.Error(field.At("type"), $"\"{type}\" must be \"string\" or \"secret\"");
            }
            var label = field.String("label", required: true);
            if (ErrorCount(field) == before)
            {
                fields.Add(new ChannelAuthFieldContribution(
                    key!,
                    type,
                    label!,
                    field.String("placeholder"),
                    field.String("help"),
                    field.String("helpUrl"),
                    field.Localized()));
            }
        }
        return new ChannelAuthContribution(kind, fields);
    }

    private static IReadOnlyList<ChannelSettingContribution> ReadChannelSettings(ManifestObject item)
    {
        var list = new List<ChannelSettingContribution>();
        foreach (var s in item.Objects("settings"))
        {
            s.WarnUnknown("key", "type", "label", "description", "default", "options", "localized");
            var before = ErrorCount(s);
            var key = s.String("key", required: true);
            var type = (s.String("type") ?? "string").Trim().ToLowerInvariant();
            var label = s.String("label", required: true);
            if (ErrorCount(s) == before)
            {
                list.Add(new ChannelSettingContribution(
                    key!,
                    type,
                    label!,
                    s.String("description"),
                    s.Raw("default")?.GetRawText(),
                    s.Strings("options"),
                    s.Localized()));
            }
        }
        return list;
    }

    private static ChannelCapabilities ReadChannelCapabilities(ManifestObject? obj)
    {
        var caps = new ChannelCapabilities();
        if (obj is not { } cap) return caps;
        cap.WarnUnknown(
            "conversations", "ingress", "text", "streaming", "deliveryReceipts", "ackDeadlineMs",
            "typing", "edit", "delete", "replyTo", "reactions", "buttons", "media",
            "voice", "mentions", "proactive", "replyWindowSec");

        var convs = cap.Strings("conversations");
        if (convs.Count > 0) caps.Conversations = [.. convs];
        if (cap.String("ingress") is { } ingress) caps.Ingress = ingress;
        if (cap.Object("text") is { } text)
        {
            text.WarnUnknown("format", "maxLength");
            if (text.String("format") is { } format) caps.Text.Format = ChannelTextFormats.Normalize(format);
            if (text.Integer("maxLength", min: 64) is { } maxLen) caps.Text.MaxLength = (int)Math.Min(maxLen, 1_000_000);
        }
        if (cap.Object("streaming") is { } streaming)
        {
            streaming.WarnUnknown("mode", "update", "minIntervalMs", "groupMinIntervalMs", "maxUpdates", "maxDurationSec", "idleExpireSec");
            if (streaming.String("mode") is { } mode) caps.Streaming.Mode = mode.Trim().ToLowerInvariant();
            if (streaming.String("update") is { } update) caps.Streaming.Update = update.Trim().ToLowerInvariant();
            if (streaming.Integer("minIntervalMs", min: 50) is { } minMs) caps.Streaming.MinIntervalMs = (int)minMs;
            if (streaming.Integer("groupMinIntervalMs", min: 50) is { } groupMinMs) caps.Streaming.GroupMinIntervalMs = (int)groupMinMs;
            if (streaming.Integer("maxUpdates", min: 1) is { } maxUpd) caps.Streaming.MaxUpdates = (int)maxUpd;
            if (streaming.Integer("maxDurationSec", min: 1) is { } maxDur) caps.Streaming.MaxDurationSec = (int)maxDur;
            if (streaming.Integer("idleExpireSec", min: 0) is { } idleSec) caps.Streaming.IdleExpireSec = (int)idleSec;
        }
        if (cap.String("deliveryReceipts") is { } receipts) caps.DeliveryReceipts = receipts.Trim().ToLowerInvariant();
        if (cap.Integer("ackDeadlineMs", min: 0) is { } ackMs) caps.AckDeadlineMs = (int)ackMs;
        caps.Typing = cap.Bool("typing", caps.Typing);
        caps.Edit = cap.Bool("edit", caps.Edit);
        caps.Delete = cap.Bool("delete", caps.Delete);
        caps.ReplyTo = cap.Bool("replyTo", caps.ReplyTo);
        caps.Reactions = cap.Bool("reactions", caps.Reactions);
        if (cap.Object("buttons") is { } buttons)
        {
            buttons.WarnUnknown("callback", "maxPerRow");
            caps.Buttons.Callback = buttons.Bool("callback", caps.Buttons.Callback);
            if (buttons.Integer("maxPerRow", min: 1) is { } maxPerRow) caps.Buttons.MaxPerRow = (int)maxPerRow;
        }
        if (cap.Object("media") is { } media)
        {
            media.WarnUnknown("inbound", "outbound", "maxUploadBytes", "maxDownloadBytes");
            var inbound = media.Strings("inbound");
            if (inbound.Count > 0) caps.Media.Inbound = [.. inbound];
            var outbound = media.Strings("outbound");
            if (outbound.Count > 0) caps.Media.Outbound = [.. outbound];
            if (media.Integer("maxUploadBytes", min: 0) is { } maxUp) caps.Media.MaxUploadBytes = maxUp;
            if (media.Integer("maxDownloadBytes", min: 0) is { } maxDown) caps.Media.MaxDownloadBytes = maxDown;
        }
        if (cap.String("voice") is { } voice) caps.Voice = voice.Trim().ToLowerInvariant();
        caps.Mentions = cap.Bool("mentions", caps.Mentions);
        if (cap.String("proactive") is { } proactive) caps.Proactive = proactive.Trim().ToLowerInvariant();
        if (cap.Integer("replyWindowSec", min: 0) is { } replyWindow) caps.ReplyWindowSec = (int)replyWindow;
        return caps;
    }

    private bool CheckId(ManifestObject item, string id)
    {
        if (id != pluginId && !id.StartsWith(pluginId + ".", StringComparison.Ordinal))
        {
            item.Log.Error(item.At("id"), $"\"{id}\" must be \"{pluginId}\" or start with \"{pluginId}.\"");
            return false;
        }
        if (!_ids.Add(id))
        {
            item.Log.Error(item.At("id"), $"\"{id}\" is used by another contribution of this plugin");
            return false;
        }
        return true;
    }

    /// <summary>A file of the package; checked to exist inside it when the package directory is known.</summary>
    private string? File(ManifestObject item, string name)
    {
        var path = item.String(name, required: true);
        if (path is null || packageDirectory is null)
        {
            return path;
        }
        if (!PackagePath.TryResolve(packageDirectory, path, out _, out var error))
        {
            item.Log.Error(item.At(name), $"\"{path}\" {error}");
            return null;
        }
        return path;
    }

    private static T Choice<T>(ManifestObject item, string name, T fallback, params (string Text, T Value)[] choices)
    {
        var text = item.String(name);
        if (text is null)
        {
            return fallback;
        }
        foreach (var (choiceText, value) in choices)
        {
            if (choiceText == text) return value;
        }
        item.Log.Error(item.At(name), $"\"{text}\" must be one of {string.Join(", ", choices.Select(c => $"\"{c.Text}\""))}");
        return fallback;
    }

    // ---------------------------------------------------------------- kinds

    private ThemeContribution ReadTheme(ManifestObject item)
    {
        var appearance = item.String("appearance", required: true);
        ThemeAppearance? parsed = appearance switch
        {
            "light" => ThemeAppearance.Light,
            "dark" => ThemeAppearance.Dark,
            _ => null,
        };
        if (appearance is not null && parsed is null)
        {
            item.Log.Error(item.At("appearance"), "must be \"light\" or \"dark\": a theme file is designed for one of them");
        }
        return new ThemeContribution(item.String("id", true)!, item.String("label", true)!, parsed ?? ThemeAppearance.Dark, File(item, "path")!, item.Localized());
    }

    private IReadOnlyList<string> ReadAgentFiles(ManifestObject c)
    {
        var paths = new List<string>();
        if (c.Raw("agents") is not { } value)
        {
            return paths;
        }
        if (value.ValueKind != JsonValueKind.Array)
        {
            c.Log.Error(c.At("agents"), "must be an array of agent definition files");
            return paths;
        }
        var i = 0;
        foreach (var entry in value.EnumerateArray())
        {
            var at = $"{c.At("agents")}[{i++}]";
            var path = entry.ValueKind switch
            {
                JsonValueKind.String => entry.GetString(),
                JsonValueKind.Object when entry.TryGetProperty("path", out var p) && p.ValueKind == JsonValueKind.String => p.GetString(),
                _ => null,
            };
            if (path is null)
            {
                c.Log.Error(at, "must be a file path or {\"path\": \"…\"}");
                continue;
            }
            if (packageDirectory is not null && !PackagePath.TryResolve(packageDirectory, path, out _, out var error))
            {
                c.Log.Error(at, $"\"{path}\" {error}");
                continue;
            }
            paths.Add(path);
        }
        return paths;
    }

    private static AgentPresetContribution ReadPreset(ManifestObject item, IReadOnlyList<PromptContribution> prompts)
    {
        var prompt = item.String("prompt");
        if (prompt is not null && prompts.All(p => p.Id != prompt))
        {
            item.Log.Warn(item.At("prompt"), $"\"{prompt}\" is not one of this plugin's prompts");
        }
        return new AgentPresetContribution(item.String("id", true)!, item.String("title", true)!, item.String("agent", true)!,
            item.String("model"), item.String("effort"), prompt, item.Localized());
    }

    private static TerminalProfileContribution ReadTerminalProfile(ManifestObject item)
    {
        var cwd = item.String("cwd");
        if (cwd is not null && (Path.IsPathRooted(cwd) || cwd.StartsWith('~')))
        {
            item.Log.Error(item.At("cwd"), "must be relative to the project directory");
        }
        return new TerminalProfileContribution(item.String("id", true)!, item.String("title", true)!, item.String("icon"),
            item.String("command", true)!, item.Strings("args"), item.StringMap("env"), cwd, item.Localized());
    }

    private static TerminalLinkContribution ReadTerminalLink(ManifestObject item)
    {
        var pattern = item.String("pattern", required: true);
        if (pattern is not null)
        {
            try
            {
                _ = new Regex(pattern, RegexOptions.None, TimeSpan.FromMilliseconds(100));
            }
            catch (ArgumentException e)
            {
                item.Log.Error(item.At("pattern"), $"is not a valid regular expression: {e.Message}");
            }
        }
        var kind = Choice(item, "kind", TerminalLinkKind.Url, ("file", TerminalLinkKind.File), ("url", TerminalLinkKind.Url));
        return new TerminalLinkContribution(pattern!, kind, item.String("template", true)!);
    }

    private KeybindingContribution ReadKeybinding(ManifestObject item)
    {
        var mac = item.String("mac");
        var other = item.String("other");
        if (mac is null && other is null)
        {
            item.Log.Error(item.Path, "needs \"mac\", \"other\" or both");
        }
        return new KeybindingContribution(Command(item)!, mac, other, item.String("when"));
    }

    private ViewContribution ReadView(ManifestObject item)
    {
        var (renderer, entry) = ReadRenderer(item);
        return new ViewContribution(
            item.String("id", true)!, item.String("title", true)!, item.String("icon"), item.Bool("launcher"),
            Choice(item, "singleton", ViewSingleton.None, ("none", ViewSingleton.None), ("project", ViewSingleton.Project), ("app", ViewSingleton.App)),
            item.Bool("restore", fallback: true), item.Localized(), renderer, entry);
    }

    private EditorContribution ReadEditor(ManifestObject item)
    {
        var selector = item.Strings("selector").Where(s => s.Trim().Length > 0).ToList();
        if (selector.Count == 0)
        {
            item.Log.Error(item.At("selector"), "must list at least one file pattern, e.g. \"*.csv\"");
        }
        var (renderer, entry) = ReadRenderer(item);
        return new EditorContribution(
            item.String("id", true)!, item.String("title", true)!, item.String("icon"), selector,
            Choice(item, "priority", EditorPriority.Default, ("default", EditorPriority.Default), ("option", EditorPriority.Option)),
            Choice(item, "access", FileAccessKind.Read, ("read", FileAccessKind.Read), ("readwrite", FileAccessKind.ReadWrite)),
            item.Integer("maxSize", min: 1), item.Bool("binary"), item.Localized(), renderer, entry);
    }

    private IReadOnlyDictionary<string, IReadOnlyList<MenuEntryContribution>> ReadMenus(ManifestObject c)
    {
        var menus = new Dictionary<string, IReadOnlyList<MenuEntryContribution>>(StringComparer.Ordinal);
        if (c.Object("menus") is not { } block)
        {
            return menus;
        }
        foreach (var (location, _) in block.Properties())
        {
            if (!MenuLocations.Contains(location, StringComparer.Ordinal))
            {
                block.Log.Warn(block.At(location), "is not a menu location known to this version of Octopus; ignored");
                continue;
            }
            var entries = Each(block, location, item => new MenuEntryContribution(
                Command(item)!, item.String("when"), item.String("group"), (int)(item.Integer("order") ?? 0)),
                "command", "when", "group", "order");
            if (entries.Count > 0) menus[location] = entries;
        }
        return menus;
    }

    private IReadOnlyList<ConfigurationProperty> ReadConfiguration(ManifestObject c)
    {
        var list = new List<ConfigurationProperty>();
        if (c.Object("configuration") is not { } configuration)
        {
            return list;
        }
        configuration.WarnUnknown("properties");
        if (configuration.Object("properties") is not { } properties)
        {
            return list;
        }
        foreach (var (key, _) in properties.Properties())
        {
            if (properties.Object(key) is not { } item) continue;
            item.WarnUnknown("type", "label", "description", "default", "options", "localized");
            if (!key.StartsWith(pluginId + ".", StringComparison.Ordinal))
            {
                item.Log.Error(item.Path, $"setting keys must start with \"{pluginId}.\"");
                continue;
            }
            var before = ErrorCount(item);
            var type = Choice(item, "type", ConfigurationType.String,
                ("string", ConfigurationType.String), ("text", ConfigurationType.Text), ("bool", ConfigurationType.Bool),
                ("number", ConfigurationType.Number), ("enum", ConfigurationType.Enum), ("file", ConfigurationType.File),
                ("list", ConfigurationType.List), ("secret", ConfigurationType.Secret), ("command", ConfigurationType.Command));
            if (!item.Has("type")) item.Log.Error(item.At("type"), "is required");
            var options = item.Strings("options");
            if (type == ConfigurationType.Enum && options.Count == 0) item.Log.Error(item.At("options"), "an enum needs its options");
            var @default = item.Raw("default");
            if (@default is { } value && !DefaultMatches(type, value, options))
            {
                item.Log.Error(item.At("default"), $"does not fit the type \"{type.ToString().ToLowerInvariant()}\"");
            }
            if (type == ConfigurationType.Secret && @default is not null)
            {
                item.Log.Error(item.At("default"), "a secret cannot have a default value");
            }
            // A default command would be one the plugin chose and the host ran: only the user writes commands.
            if (type == ConfigurationType.Command && @default is not null)
            {
                item.Log.Error(item.At("default"), "a command cannot have a default value");
            }
            var label = item.String("label", required: true);
            if (ErrorCount(item) == before)
            {
                list.Add(new ConfigurationProperty(key, type, label!, item.String("description"), @default?.GetRawText(), options, item.Localized()));
            }
        }
        return list;
    }

    private static bool DefaultMatches(ConfigurationType type, JsonElement value, IReadOnlyList<string> options) => type switch
    {
        ConfigurationType.Bool => value.ValueKind is JsonValueKind.True or JsonValueKind.False,
        ConfigurationType.Number => value.ValueKind == JsonValueKind.Number,
        ConfigurationType.List => value.ValueKind == JsonValueKind.Array && value.EnumerateArray().All(v => v.ValueKind == JsonValueKind.String),
        ConfigurationType.Enum => value.ValueKind == JsonValueKind.String && options.Contains(value.GetString()!),
        _ => value.ValueKind == JsonValueKind.String,
    };

    private static readonly HashSet<string> SupportedBinaryPlatforms = new(StringComparer.Ordinal)
    {
        "darwin-arm64", "darwin-x64", "linux-x64", "linux-arm64", "win32-x64", "win32-arm64",
    };

    private static readonly Regex BinaryIdPattern = new(@"^[A-Za-z0-9][A-Za-z0-9._-]{0,63}$", RegexOptions.CultureInvariant);

    private IReadOnlyList<BinaryContribution> ReadBinaries(ManifestObject c)
    {
        var list = new List<BinaryContribution>();
        foreach (var item in c.Objects("binaries"))
        {
            item.WarnUnknown("id", "title", "description", "source", "localized");
            var before = ErrorCount(item);
            var id = item.String("id", required: true)?.Trim();
            if (id is not null)
            {
                if (!BinaryIdPattern.IsMatch(id) || id.Contains("..", StringComparison.Ordinal))
                {
                    item.Log.Error(item.At("id"), $"\"{id}\" is not a valid binary id (letters, digits, '.', '-', '_' only)");
                    continue;
                }
                var qualified = $"binary:{id}";
                if (!_ids.Add(qualified))
                {
                    item.Log.Error(item.At("id"), $"binary \"{id}\" is already declared by this plugin");
                    continue;
                }
            }

            var title = item.String("title") ?? id ?? "";
            var sourceObj = item.Object("source");
            if (sourceObj is null)
            {
                item.Log.Error(item.At("source"), "is required");
                continue;
            }
            var source = ReadBinarySource(sourceObj.Value);
            if (ErrorCount(item) == before && source is not null)
            {
                list.Add(new BinaryContribution(id!, title, item.String("description"), source, item.Localized()));
            }
        }
        return list;
    }

    private static BinarySourceSpec? ReadBinarySource(ManifestObject source)
    {
        source.WarnUnknown("type", "baseUrl", "versionUrl", "versionField", "version", "checksumFile", "targets", "maxArchiveBytes", "maxUnpackedBytes");
        var type = (source.String("type") ?? "static").Trim().ToLowerInvariant();
        if (type is not ("static" or "version-manifest"))
        {
            source.Log.Error(source.At("type"), $"\"{type}\" must be \"static\" or \"version-manifest\"");
            return null;
        }

        var baseUrl = source.String("baseUrl")?.Trim() ?? "";
        if (baseUrl.Length > 0 && (!Uri.TryCreate(baseUrl, UriKind.Absolute, out var baseUri) || !string.Equals(baseUri.Scheme, "https", StringComparison.OrdinalIgnoreCase)))
        {
            source.Log.Error(source.At("baseUrl"), "must be an https:// URL");
        }

        var versionUrl = source.String("versionUrl")?.Trim();
        var versionField = source.String("versionField")?.Trim();
        var version = source.String("version")?.Trim();
        var checksumFile = source.String("checksumFile")?.Trim();

        if (type == "version-manifest")
        {
            if (string.IsNullOrEmpty(versionUrl) || !Uri.TryCreate(versionUrl, UriKind.Absolute, out var vUri) || !string.Equals(vUri.Scheme, "https", StringComparison.OrdinalIgnoreCase))
            {
                source.Log.Error(source.At("versionUrl"), "version-manifest source requires an https:// versionUrl");
            }
            if (string.IsNullOrEmpty(versionField))
            {
                source.Log.Error(source.At("versionField"), "version-manifest source requires versionField (e.g. \"data.latest_version\")");
            }
            if (string.IsNullOrEmpty(baseUrl))
            {
                source.Log.Error(source.At("baseUrl"), "version-manifest source requires an https:// baseUrl");
            }
            if (string.IsNullOrEmpty(checksumFile))
            {
                source.Log.Error(source.At("checksumFile"), "version-manifest source requires checksumFile for mandatory SHA-256 verification");
            }
        }
        else if (string.IsNullOrEmpty(version))
        {
            source.Log.Error(source.At("version"), "static binary source requires version");
        }

        Dictionary<string, BinaryTargetSpec> targets = [with(StringComparer.Ordinal)];
        if (source.Object("targets") is not { } targetsObj)
        {
            source.Log.Error(source.At("targets"), "must declare at least one platform target");
            return null;
        }

        foreach (var (platform, _) in targetsObj.Properties())
        {
            if (!SupportedBinaryPlatforms.Contains(platform))
            {
                targetsObj.Log.Warn(targetsObj.At(platform), $"unknown platform target \"{platform}\"");
                continue;
            }
            if (targetsObj.Object(platform) is not { } t) continue;
            t.WarnUnknown("archive", "format", "entry", "sha256", "url");
            var archive = t.String("archive")?.Trim() ?? "";
            var url = t.String("url")?.Trim();
            if (string.IsNullOrEmpty(archive) && string.IsNullOrEmpty(url))
            {
                t.Log.Error(t.Path, "requires \"archive\" (combined with baseUrl) or \"url\"");
                continue;
            }
            if (!string.IsNullOrEmpty(url) && (!Uri.TryCreate(url, UriKind.Absolute, out var tUri) || !string.Equals(tUri.Scheme, "https", StringComparison.OrdinalIgnoreCase)))
            {
                t.Log.Error(t.At("url"), "must be an https:// URL");
                continue;
            }
            if (string.IsNullOrEmpty(url) && string.IsNullOrEmpty(baseUrl))
            {
                t.Log.Error(t.At("archive"), "requires source.baseUrl when target.url is omitted");
                continue;
            }
            var format = (t.String("format") ?? "raw").Trim().ToLowerInvariant();
            if (format is not ("tar.gz" or "zip" or "raw"))
            {
                t.Log.Error(t.At("format"), $"\"{format}\" must be \"tar.gz\", \"zip\", or \"raw\"");
                continue;
            }
            var entry = t.String("entry", required: true)?.Trim();
            if (string.IsNullOrEmpty(entry) || entry.StartsWith('/') || entry.Contains('\\') || entry.Split('/').Any(s => s is "" or "." or ".."))
            {
                t.Log.Error(t.At("entry"), "must be a safe relative executable path inside the archive");
                continue;
            }
            var sha256 = t.String("sha256")?.Trim().ToLowerInvariant();
            if (type == "static" && string.IsNullOrEmpty(checksumFile) && (string.IsNullOrEmpty(sha256) || sha256.Length != 64 || !sha256.All(Uri.IsHexDigit)))
            {
                t.Log.Error(t.At("sha256"), "static binary target requires a 64-char hex sha256 (or source.checksumFile)");
                continue;
            }
            if (!string.IsNullOrEmpty(sha256) && (sha256.Length != 64 || !sha256.All(Uri.IsHexDigit)))
            {
                t.Log.Error(t.At("sha256"), "must be a 64-character hexadecimal SHA-256 digest");
                continue;
            }
            targets[platform] = new BinaryTargetSpec(archive, format, entry, sha256, url);
        }

        if (targets.Count == 0)
        {
            source.Log.Error(source.At("targets"), "must declare at least one valid platform target");
            return null;
        }

        var maxArchive = Math.Clamp(source.Integer("maxArchiveBytes", min: 1024) ?? (128L * 1024 * 1024), 1024, 256L * 1024 * 1024);
        var maxUnpacked = Math.Clamp(source.Integer("maxUnpackedBytes", min: 1024) ?? (256L * 1024 * 1024), 1024, 512L * 1024 * 1024);
        return new BinarySourceSpec(type, baseUrl, versionUrl, versionField, version, checksumFile, targets, maxArchive, maxUnpacked);
    }
}
