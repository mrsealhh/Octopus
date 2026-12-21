using System.Text.Json.Nodes;
using AwA.Arc;
using AwAUI.Svg;

namespace Octopus.App.Plugins;

/// <summary>Event sink connecting declarative plugin UI nodes to a plugin runtime host.</summary>
public interface IAwPluginUiEventSink
{
    void Fire(string handlerId, JsonArray args);

    void ExecuteCommand(string commandId, JsonArray args);

    Task<string?> PickPathAsync(bool folder, string? title);
}

/// <summary>Zero-reflection typed JSON property readers for plugin declarative UI trees.</summary>
public static class AwPluginUiProps
{
    public static string? Str(JsonObject props, string name) =>
        props[name] is JsonValue value && value.TryGetValue<string>(out var s) ? s : null;

    public static double? Num(JsonObject props, string name)
    {
        if (props[name] is not JsonValue value)
        {
            return null;
        }

        if (value.TryGetValue<double>(out var d) && double.IsFinite(d))
        {
            return d;
        }

        if (value.TryGetValue<long>(out var l))
        {
            return l;
        }

        if (value.TryGetValue<int>(out var i))
        {
            return i;
        }

        return null;
    }

    public static bool? Bool(JsonObject props, string name) =>
        props[name] is JsonValue value && value.TryGetValue<bool>(out var b) ? b : null;

    public static JsonArray? Arr(JsonObject props, string name) =>
        props[name] as JsonArray;

    public static string? Handler(JsonObject props, string name) =>
        props[name] is JsonObject obj && obj["$h"] is JsonValue v && v.TryGetValue<string>(out var id)
            ? id
            : null;

    public static int SpacePx(double level) => (int)Math.Round(Math.Clamp(level, 0, 12) * 4);
}

/// <summary>Zero-reflection static lookup from plugin icon names to <see cref="ArcIcons"/> SVG documents.</summary>
public static class AwPluginIconCatalog
{
    public static SvgDocument Resolve(string? name) => (name ?? string.Empty).Trim().ToLowerInvariant() switch
    {
        "activity" => ArcIcons.Activity,
        "alert" or "triangle-alert" or "warning" => ArcIcons.TriangleAlert,
        "archive" => ArcIcons.Archive,
        "arrow-down" => ArcIcons.ArrowDown,
        "arrow-left" => ArcIcons.ArrowLeft,
        "arrow-right" => ArcIcons.ArrowRight,
        "arrow-up" => ArcIcons.ArrowUp,
        "bar-chart" or "chart-bar" => ArcIcons.ChartBar,
        "bell" => ArcIcons.Bell,
        "bookmark" => ArcIcons.Bookmark,
        "box" => ArcIcons.Box,
        "bug" => ArcIcons.Bug,
        "calendar" => ArcIcons.Calendar,
        "check" => ArcIcons.Check,
        "circle-check" or "success" => ArcIcons.CircleCheck,
        "circle-x" or "error" => ArcIcons.CircleX,
        "clock" => ArcIcons.Clock,
        "cloud" => ArcIcons.Cloud,
        "code" => ArcIcons.Code,
        "copy" => ArcIcons.Copy,
        "cpu" => ArcIcons.Cpu,
        "database" => ArcIcons.Database,
        "download" => ArcIcons.Download,
        "external-link" => ArcIcons.ExternalLink,
        "eye" => ArcIcons.Eye,
        "file" => ArcIcons.File,
        "file-code" => ArcIcons.FileCode,
        "file-text" => ArcIcons.FileText,
        "filter" => ArcIcons.Filter,
        "folder" => ArcIcons.Folder,
        "folder-open" => ArcIcons.FolderOpen,
        "gauge" => ArcIcons.Gauge,
        "git-branch" => ArcIcons.GitBranch,
        "globe" => ArcIcons.Globe,
        "heart" => ArcIcons.Heart,
        "info" => ArcIcons.Info,
        "key" => ArcIcons.Key,
        "layers" => ArcIcons.Layers,
        "line-chart" or "chart-line" => ArcIcons.ChartLine,
        "link" => ArcIcons.Link,
        "list" => ArcIcons.List,
        "lock" => ArcIcons.Lock,
        "mail" => ArcIcons.Mail,
        "message" or "message-square" => ArcIcons.MessageSquare,
        "package" => ArcIcons.Package,
        "palette" => ArcIcons.Palette,
        "pause" => ArcIcons.Pause,
        "pencil" or "edit" => ArcIcons.Pencil,
        "pin" => ArcIcons.Pin,
        "play" => ArcIcons.Play,
        "plus" => ArcIcons.Plus,
        "refresh" or "refresh-cw" => ArcIcons.RefreshCw,
        "search" => ArcIcons.Search,
        "send" => ArcIcons.Send,
        "server" => ArcIcons.Server,
        "settings" => ArcIcons.Settings,
        "shield" => ArcIcons.Shield,
        "sparkles" => ArcIcons.Sparkles,
        "square" => ArcIcons.Square,
        "star" => ArcIcons.Star,
        "tag" => ArcIcons.Tag,
        "terminal" => ArcIcons.Terminal,
        "trash" or "trash-2" => ArcIcons.Trash2,
        "trending-up" => ArcIcons.TrendingUp,
        "trending-down" => ArcIcons.TrendingDown,
        "upload" => ArcIcons.Upload,
        "user" => ArcIcons.User,
        "wrench" => ArcIcons.Wrench,
        "x" or "close" => ArcIcons.X,
        "zap" => ArcIcons.Zap,
        _ => ArcIcons.Package,
    };
}
