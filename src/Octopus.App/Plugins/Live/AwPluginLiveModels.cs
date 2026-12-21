using System.Text.Json.Nodes;
using AwA.Arc;
using Octopus.Agents;
using Octopus.Agents.Probes;
using Octopus.Agents.Signals;
using Octopus.App.Activity;
using Octopus.App.Appearance;
using Octopus.App.Appearance.Overlays;
using Octopus.App.Explorer;
using Octopus.App.Platform;
using Octopus.App.Services;
using Octopus.Core.Plugins;
using Octopus.FileSystem;
using Octopus.Git;
using Octopus.Platform;
using Octopus.Plugins;
using Octopus.Plugins.Runtime;
using Octopus.Plugins.Security;
using Octopus.Storage;

namespace Octopus.App.Plugins.Live;

/// <summary>
/// Configuration options for <see cref="AwPluginRuntimeHost"/>. Every external dependency is optional so the host
/// can attach to a live desktop DI container or spin up in an isolated temporary directory for tests without
/// touching <c>~/.octopus</c>.
/// </summary>
public sealed class AwPluginRuntimeHostOptions
{
    public IReadOnlyList<string> BuiltinPluginRoots { get; init; } = [];

    public Func<IReadOnlyList<string>>? DevPluginDirectories { get; init; }

    public SemanticVersion? AppVersion { get; init; }

    public PluginManagerOptions? ManagerOptions { get; init; }

    public IPluginConsent? Consent { get; init; }

    public IAppPaths? Paths { get; init; }

    public IPluginStateStore? StateStore { get; init; }

    public ISettingsStore? Settings { get; init; }

    public AwThemeService? ThemeService { get; init; }

    public AwThemeEffectsState? EffectsState { get; init; }

    public AwPluginTextEditorBridge? TextEditorBridge { get; init; }

    public AwExplorerPanelState? ExplorerState { get; init; }

    public IProjectService? ProjectService { get; init; }

    public IPluginProjectContext? ProjectContext { get; init; }

    public IPluginDeviceContext? DeviceContext { get; init; }

    public IGitService? GitService { get; init; }

    public IAgentCatalog? AgentCatalog { get; init; }

    public IAgentScanner? AgentScanner { get; init; }

    public ISessionTelemetryService? TelemetryService { get; init; }

    public ISignalHub? SignalHub { get; init; }

    public IProbeRunner? ProbeRunner { get; init; }

    public ISecretStore? SecretStore { get; init; }

    public IFileAccessService? FileAccessService { get; init; }

    public ITrashService? TrashService { get; init; }

    public IFileOpener? FileOpener { get; init; }

    public AwPlatformServices? PlatformServices { get; init; }

    public ILoginEnvironment? LoginEnvironment { get; init; }

    public IExecutableLocator? ExecutableLocator { get; init; }

    public UserHome? UserHome { get; init; }

    public Func<bool, string?, Task<string?>>? PathPicker { get; init; }
}

/// <summary>Live top-bar/header indicator contributed by a plugin (<c>contributes.indicators</c>).</summary>
public sealed record AwPluginIndicatorSnapshot(
    string Id,
    string PluginId,
    string Title,
    string? Text,
    string? IconName,
    string? Tooltip,
    string? Level,
    double? Value,
    bool Visible);

/// <summary>One toast emitted by a plugin via <c>ui.toast</c>.</summary>
public sealed record AwPluginToastRecord(
    string Id,
    string PluginId,
    string Message,
    ToastTone Tone,
    bool Persistent,
    double? DurationMs,
    IReadOnlyList<AwPluginToastAction> Actions,
    DateTimeOffset CreatedAt);

public sealed record AwPluginToastAction(string Label, string? CommandId, string? HandlerId);

/// <summary>One notification emitted by a plugin via <c>notifications.show</c>.</summary>
public sealed record AwPluginNotificationRecord(
    string Id,
    string PluginId,
    string Title,
    string Body,
    ToastTone Tone,
    double? DurationMs,
    string? ClickHandlerId,
    DateTimeOffset CreatedAt);

/// <summary>One modal dialog opened by a plugin via <c>ui.showDialog</c>.</summary>
public sealed record AwPluginDialogRecord(
    string PluginId,
    string InstanceId,
    string Title,
    string Size,
    JsonNode? Tree,
    IAwPluginUiEventSink EventSink);

/// <summary>One progress reporter started by a plugin via <c>ui.withProgress</c>.</summary>
public sealed record AwPluginProgressRecord(
    string PluginId,
    string Id,
    string Title,
    bool Cancellable,
    double? Value,
    string? Message);

/// <summary>Sidebar/tab item decoration contributed via <c>decorations.setItemDecoration</c>.</summary>
public sealed record AwPluginItemDecoration(
    string PluginId,
    string ItemId,
    string? Badge,
    string? Color,
    string? Tooltip);

/// <summary>File-tree decoration contributed via <c>decorations.registerFileDecorationProvider</c>.</summary>
public sealed record AwPluginFileDecoration(
    string PluginId,
    string Path,
    string? Badge,
    string? Color,
    string? Tooltip,
    bool Propagate = false);

/// <summary>Plugin command metadata exposed for command palette and QuickJump enumeration.</summary>
public sealed record AwPluginCommandDescriptor(
    string PluginId,
    string PluginName,
    string CommandId,
    string Title,
    string? Category,
    string? IconName);

/// <summary>Plugin-contributed right panel metadata tracked by <see cref="AwPluginPanelsHost"/>.</summary>
public sealed record AwPluginPanelDescriptor(
    PluginHost Host,
    PanelContribution Contribution,
    string DisplayTitle,
    string? NormalizedIcon,
    string? Badge,
    string? BadgeColor,
    string? Tooltip)
{
    public string Id => Contribution.Id;

    public string PluginId => Host.Id;
}

/// <summary>Plugin-contributed tab view metadata tracked by <see cref="AwPluginViewsHost"/>.</summary>
public sealed record AwPluginViewDescriptor(
    PluginHost Host,
    ViewContribution Contribution,
    string DisplayTitle,
    string? NormalizedIcon)
{
    public string Id => Contribution.Id;

    public string PluginId => Host.Id;
}

/// <summary>Plugin-contributed sidebar section metadata.</summary>
public sealed record AwPluginSidebarSectionDescriptor(
    PluginHost Host,
    NamedContribution Contribution,
    string DisplayTitle,
    string? NormalizedIcon)
{
    public string Id => Contribution.Id;

    public string PluginId => Host.Id;
}

/// <summary>Plugin-contributed sidebar layout metadata.</summary>
public sealed record AwPluginSidebarLayoutDescriptor(
    PluginHost Host,
    SidebarLayoutContribution Contribution,
    string DisplayTitle,
    string? DisplayDescription,
    string? NormalizedIcon)
{
    public string Id => Contribution.Id;

    public string PluginId => Host.Id;
}

/// <summary>Plugin-contributed declarative workbench layout preset.</summary>
public sealed record AwPluginLayoutPresetDescriptor(
    PluginHost Host,
    LayoutPresetContribution Contribution,
    string DisplayTitle,
    string? DisplayDescription)
{
    public string Id => Contribution.Id;

    public string PluginId => Host.Id;
}

/// <summary>Plugin-contributed menu item resolved for a specific menu location.</summary>
public sealed record AwPluginMenuEntry(
    PluginHost Host,
    string Location,
    MenuEntryContribution Contribution,
    string CommandId,
    string Title,
    string? NormalizedIcon,
    string? Group,
    int Order,
    string PluginName)
{
    public string FullId => $"plugin:{Host.Id}:{CommandId}";
}

/// <summary>Plugin-contributed workbench slot entry (<c>contributes.slots</c>).</summary>
public sealed record AwPluginSlotEntry(
    PluginHost Host,
    SlotContribution Contribution,
    bool IsRegistered);

/// <summary>Plugin-contributed color theme option (manifest file or runtime registered).</summary>
public sealed record AwPluginThemeOption(
    string Key,
    string PluginId,
    string Label,
    ThemeAppearance Appearance,
    Func<ThemeDefinition?> Load);

/// <summary>Inline declarative ViewZone contributed into a code editor via <c>textEditor.setViewZone</c>.</summary>
public sealed record AwPluginEditorViewZone(
    string PluginId,
    string EditorId,
    string ZoneId,
    string InstanceId,
    int AfterLine,
    double? HeightInLines,
    JsonNode? Tree,
    IAwPluginUiEventSink EventSink);

/// <summary>Custom file editor contribution metadata (<c>contributes.editors</c>).</summary>
public sealed record AwPluginCustomEditorDescriptor(
    PluginHost Host,
    EditorContribution Contribution,
    string DisplayTitle,
    string? NormalizedIcon)
{
    public string Id => Contribution.Id;

    public string PluginId => Host.Id;
}

/// <summary>
/// Zero-reflection JSON and metadata helpers for the live AwAUI plugin host.
/// Never calls generic <c>JsonValue.Create&lt;T&gt;</c> or <c>JsonArray.Add&lt;T&gt;</c>.
/// </summary>
internal static class AwPluginLiveHelpers
{
    public static string? NormalizeIconName(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        var trimmed = raw.Trim();
        if (trimmed.StartsWith("lucide:", StringComparison.OrdinalIgnoreCase))
        {
            trimmed = trimmed["lucide:".Length..].Trim();
        }

        return trimmed.Length > 0 ? trimmed : null;
    }

    public static ToastTone ParseToastTone(string? kind) => (kind ?? string.Empty).Trim().ToLowerInvariant() switch
    {
        "success" => ToastTone.Success,
        "warning" or "warn" => ToastTone.Warning,
        "danger" or "error" => ToastTone.Danger,
        _ => ToastTone.Info,
    };

    public static BadgeVariant ParseBadgeVariant(string? level) => (level ?? string.Empty).Trim().ToLowerInvariant() switch
    {
        "accent" or "info" => BadgeVariant.Accent,
        "success" => BadgeVariant.Success,
        "warning" or "warn" => BadgeVariant.Warning,
        "danger" or "error" => BadgeVariant.Danger,
        "outline" => BadgeVariant.Outline,
        "secondary" => BadgeVariant.Secondary,
        _ => BadgeVariant.Default,
    };

    public static string? Str(JsonObject? obj, string key) =>
        obj is not null && obj[key] is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;

    public static bool? Bool(JsonObject? obj, string key) =>
        obj is not null && obj[key] is JsonValue v && v.TryGetValue<bool>(out var b) ? b : null;

    public static double? Num(JsonObject? obj, string key)
    {
        if (obj is null || obj[key] is not JsonValue v)
        {
            return null;
        }

        if (v.TryGetValue<double>(out var d) && double.IsFinite(d))
        {
            return d;
        }

        if (v.TryGetValue<long>(out var l))
        {
            return l;
        }

        if (v.TryGetValue<int>(out var i))
        {
            return i;
        }

        return null;
    }

    public static int? Int(JsonObject? obj, string key)
    {
        if (obj is null || obj[key] is not JsonValue v)
        {
            return null;
        }

        if (v.TryGetValue<int>(out var i))
        {
            return i;
        }

        if (v.TryGetValue<long>(out var l) && l is >= int.MinValue and <= int.MaxValue)
        {
            return (int)l;
        }

        if (v.TryGetValue<double>(out var d) && double.IsFinite(d) && d is >= int.MinValue and <= int.MaxValue)
        {
            return (int)d;
        }

        return null;
    }

    public static JsonNode? CloneProperty(PluginCall call, string key) => call[key]?.DeepClone();

    public static void AddNode(JsonArray array, JsonNode? node) => array.Add(node);

    public static void AddString(JsonArray array, string? value) =>
        array.Add((JsonNode?)(value is null ? null : JsonValue.Create(value)));

    public static void AddBool(JsonArray array, bool value) =>
        array.Add((JsonNode)JsonValue.Create(value));

    public static void AddInt(JsonArray array, int value) =>
        array.Add((JsonNode)JsonValue.Create(value));

    public static JsonArray CreateArgs(params JsonNode?[] nodes)
    {
        var array = new JsonArray();
        for (var i = 0; i < nodes.Length; i++)
        {
            array.Add(nodes[i]);
        }

        return array;
    }

    public static string LanguageOf(ISettingsStore settings) =>
        settings.Current.Appearance.Language is { Length: > 0 } lang ? lang : "zh-CN";

    public static string PluginNameOf(PluginHost host, string language) =>
        host.Manifest.Localized.Pick(language, "name") ?? host.Manifest.Name;

    public static string ViewTitleOf(ViewContribution view, string language) =>
        view.Localized.Pick(language, "title") ?? view.Title;

    public static string PanelTitleOf(PanelContribution panel, string language) =>
        panel.Localized.Pick(language, "title") ?? panel.Title;

    public static string EditorTitleOf(EditorContribution editor, string language) =>
        editor.Localized.Pick(language, "title") ?? editor.Title;

    public static string StatusBarTitleOf(StatusBarContribution item, string language) =>
        item.Localized.Pick(language, "title") ?? item.Title;
}
