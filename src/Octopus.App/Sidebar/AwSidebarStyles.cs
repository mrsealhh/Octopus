using System.Globalization;
using AwA.Arc;
using AwAUI.Platform;
using AwAUI.Svg;
using AwAUI.UI;
using Octopus.App.Common;
using Octopus.App.Composition;
using Octopus.Platform;
using Octopus.Localization;

namespace Octopus.App.Sidebar;

/// <summary>
/// Registers Arc-aligned CSS styles, cached Lucide SVG icons, cached thumbnail image resolution,
/// and calm activity indicator helpers for the Sidebar ecosystem (1:1 Avalonia parity).
/// </summary>
[StylesheetAsset("AwSidebarStyles.css")]
public static partial class AwSidebarStyles
{
    public const string SourceName = "octopus:sidebar/styles.css";

    public const int MaxCachedIcons = 64;
    public const long MaxCachedIconBytes = 16L * 1024 * 1024;
    private const long MaxSingleIconBytes = 4L * 1024 * 1024;

    private static int s_registered;
    private static readonly AwBoundedImageCache IconCache = new(
        "sidebar-icon",
        MaxCachedIcons,
        MaxCachedIconBytes,
        MaxSingleIconBytes);

    internal static int CachedIconCount => IconCache.Count;

    internal static long CachedIconBytes => IconCache.TotalBytes;

    public static void ClearIconCache() => IconCache.Clear();

    /// <summary>
    /// Returns true when <paramref name="e"/> represents a right-click or macOS Ctrl+click context-menu trigger
    /// that must not select rows, toggle groups, or start drag-and-drop gestures.
    /// </summary>
    internal static bool IsContextMenuGesture(PointerEvent e) =>
        e.Button == PointerButtons.Right
        || e.Buttons.HasFlag(PointerButtons.Right)
        || e.Modifiers.HasFlag(KeyModifiers.Control);

    /// <summary>Lucide <c>bot</c> vector icon matching Avalonia's <c>ProjectRailView</c>.</summary>
    public static SvgDocument BotIcon { get; } = SvgDocument.Parse(
        """
        <svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round">
          <path d="M12 8V4H8" />
          <rect width="16" height="12" x="4" y="8" rx="2" />
          <path d="M2 14h2" />
          <path d="M20 14h2" />
          <path d="M15 13v2" />
          <path d="M9 13v2" />
        </svg>
        """);

    /// <summary>Lucide <c>blocks</c> vector icon matching Avalonia's Plugin Marketplace button.</summary>
    public static SvgDocument BlocksIcon { get; } = SvgDocument.Parse(
        """
        <svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round">
          <rect width="7" height="7" x="14" y="3" rx="1" />
          <path d="M10 21V8a1 1 0 0 0-1-1H4a1 1 0 0 0-1 1v12a1 1 0 0 0 1 1h12a1 1 0 0 0 1-1v-5a1 1 0 0 0-1-1H3" />
        </svg>
        """);

    /// <summary>Lucide <c>folder-input</c> vector icon matching Avalonia's Import External button.</summary>
    public static SvgDocument FolderInputIcon { get; } = SvgDocument.Parse(
        """
        <svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round">
          <path d="M2 9V5a2 2 0 0 1 2-2h3.9a2 2 0 0 1 1.69.9l.81 1.2a2 2 0 0 0 1.67.9H20a2 2 0 0 1 2 2v10a2 2 0 0 1-2 2H4a2 2 0 0 1-2-2v-1" />
          <path d="M2 13h10" />
          <path d="m9 16 3-3-3-3" />
        </svg>
        """);

    /// <summary>Lucide <c>git-fork</c> vector icon matching Avalonia's Fan-out Dispatch button.</summary>
    public static SvgDocument GitForkIcon { get; } = SvgDocument.Parse(
        """
        <svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round">
          <circle cx="12" cy="18" r="3" />
          <circle cx="6" cy="6" r="3" />
          <circle cx="18" cy="6" r="3" />
          <path d="M18 9v2c0 .6-.4 1-1 1H7c-.6 0-1-.4-1-1V9" />
          <path d="M12 12v3" />
        </svg>
        """);

    /// <summary>Lucide <c>git-merge</c> vector icon matching Avalonia's Worktree Convergence button.</summary>
    public static SvgDocument GitMergeIcon { get; } = SvgDocument.Parse(
        """
        <svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round">
          <circle cx="18" cy="18" r="3" />
          <circle cx="6" cy="6" r="3" />
          <path d="M6 21V9a9 9 0 0 0 9 9" />
        </svg>
        """);

    /// <summary>Lucide <c>square-terminal</c> vector icon matching Avalonia's terminal session row icon.</summary>
    public static SvgDocument SquareTerminalIcon { get; } = SvgDocument.Parse(
        """
        <svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round">
          <path d="m7 11 2-2-2-2" />
          <path d="M11 13h4" />
          <rect width="18" height="18" x="3" y="3" rx="2" ry="2" />
        </svg>
        """);

    /// <summary>Lucide <c>laptop</c> vector icon matching Avalonia's local device badge default.</summary>
    public static SvgDocument LaptopIcon { get; } = SvgDocument.Parse(
        """
        <svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round">
          <path d="M18 5a2 2 0 0 1 2 2v8.526a2 2 0 0 0 .212.897l1.068 2.127a1 1 0 0 1-.9 1.45H3.62a1 1 0 0 1-.9-1.45l1.068-2.127A2 2 0 0 0 4 15.526V7a2 2 0 0 1 2-2z" />
          <path d="M20.054 15.987H3.946" />
        </svg>
        """);

    /// <summary>Lucide <c>pin-off</c> vector icon.</summary>
    public static SvgDocument PinOffIcon { get; } = SvgDocument.Parse(
        """
        <svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round">
          <path d="M12 17v5" />
          <path d="M15 9.34V7a1 1 0 0 1 1-1 2 2 0 0 0 0-4H7.89" />
          <path d="m2 2 20 20" />
          <path d="M9 9v1.76a2 2 0 0 1-1.11 1.79l-1.78.9A2 2 0 0 0 5 15.24V16a1 1 0 0 0 1 1h11" />
        </svg>
        """);

    private static SvgDocument RocketIcon { get; } = SvgDocument.Parse(
        """
        <svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round">
          <path d="M4.5 16.5c-1.5 1.26-2 5-2 5s3.74-.5 5-2c.71-.84.7-2.13-.09-2.91a2.18 2.18 0 0 0-2.91-.09z" />
          <path d="m12 15-3-3a22 22 0 0 1 2-3.95A12.88 12.88 0 0 1 22 2c0 2.72-.78 7.5-6 11a22.35 22.35 0 0 1-4 2z" />
          <path d="M9 12H4s.55-3.03 2-4c1.62-1.08 5 0 5 0" />
          <path d="M12 15v5s3.03-.55 4-2c1.08-1.62 0-5 0-5" />
        </svg>
        """);

    private static SvgDocument Gamepad2Icon { get; } = SvgDocument.Parse(
        """
        <svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round">
          <line x1="6" x2="10" y1="11" y2="11" />
          <line x1="8" x2="8" y1="9" y2="13" />
          <line x1="15" x2="15.01" y1="12" y2="12" />
          <line x1="18" x2="18.01" y1="10" y2="10" />
          <path d="M17.32 5H6.68a4 4 0 0 0-3.978 3.59c-.006.052-.01.101-.017.152C2.604 9.416 2 14.456 2 16a3 3 0 0 0 3 3c1 0 1.5-.5 2-1l1.414-1.414A2 2 0 0 1 9.828 16h4.344a2 2 0 0 1 1.414.586L17 18c.5.5 1 1 2 1a3 3 0 0 0 3-3c0-1.545-.604-6.584-.685-7.258-.007-.05-.011-.1-.017-.151A4 4 0 0 0 17.32 5z" />
        </svg>
        """);

    private static SvgDocument FlaskConicalIcon { get; } = SvgDocument.Parse(
        """
        <svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round">
          <path d="M14 2v6a2 2 0 0 0 .245.96l5.51 10.08A2 2 0 0 1 18 22H6a2 2 0 0 1-1.755-2.96l5.51-10.08A2 2 0 0 0 10 8V2" />
          <path d="M6.453 15h11.094" />
          <path d="M8.5 2h7" />
        </svg>
        """);

    private static SvgDocument PuzzleIcon { get; } = SvgDocument.Parse(
        """
        <svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round">
          <path d="M15.39 4.39a1 1 0 0 0 1.68-.474 2.5 2.5 0 1 1 3.014 3.015 1 1 0 0 0-.474 1.68l1.683 1.682a2.414 2.414 0 0 1 0 3.414L19.61 15.39a1 1 0 0 1-1.68-.474 2.5 2.5 0 1 0-3.014 3.015 1 1 0 0 1 .474 1.68l-1.683 1.682a2.414 2.414 0 0 1-3.414 0L8.61 19.61a1 1 0 0 0-1.68.474 2.5 2.5 0 1 1-3.014-3.015 1 1 0 0 0 .474-1.68l-1.683-1.682a2.414 2.414 0 0 1 0-3.414L4.39 8.61a1 1 0 0 1 1.68.474 2.5 2.5 0 1 0 3.014-3.015 1 1 0 0 1-.474-1.68l1.683-1.682a2.414 2.414 0 0 1 3.414 0z" />
        </svg>
        """);

    private static SvgDocument LeafIcon { get; } = SvgDocument.Parse(
        """
        <svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round">
          <path d="M11 20A7 7 0 0 1 9.8 6.1C15.5 5 17 4.48 19 2c1 2 2 4.18 2 8 0 5.5-4.78 10-10 10Z" />
          <path d="M2 21c0-3 1.85-5.36 5.08-6C9.5 14.52 12 13 13 12" />
        </svg>
        """);

    private static SvgDocument FlameIcon { get; } = SvgDocument.Parse(
        """
        <svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round">
          <path d="M8.5 14.5A2.5 2.5 0 0 0 11 12c0-1.38-.5-2-1-3-1.072-2.143-.224-4.054 2-6 .5 2.5 2 4.9 4 6.5 2 1.6 3 3.5 3 5.5a7 7 0 1 1-14 0c0-1.153.433-2.294 1-3a2.5 2.5 0 0 0 2.5 2.5z" />
        </svg>
        """);

    private static SvgDocument PlugIcon { get; } = SvgDocument.Parse(
        """
        <svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round">
          <path d="M12 22v-5" />
          <path d="M9 8V2" />
          <path d="M15 8V2" />
          <path d="M18 8v5a4 4 0 0 1-4 4h-4a4 4 0 0 1-4-4V8Z" />
        </svg>
        """);

    /// <summary>Ordered Lucide icon names offered in the Project/Device Appearance dialog (1:1 with Avalonia's <c>ProjectIcons.Offered</c>).</summary>
    public static IReadOnlyList<string> OfferedProjectIconNames { get; } =
    [
        "Code", "Terminal", "Globe", "Server", "Database", "Cloud", "Smartphone", "Monitor", "Laptop",
        "Cpu", "Bot", "Brain", "Sparkles", "Rocket", "Zap", "Flame", "Star", "Heart", "Gamepad2",
        "Music", "Camera", "BookOpen", "FileText", "Package", "Puzzle", "Wrench", "FlaskConical",
        "Shield", "Leaf", "Plug",
    ];

    /// <summary>Resolves a Lucide icon name stored on a project, device, or bot to a cached <see cref="SvgDocument"/>.</summary>
    public static SvgDocument? ResolveProjectLucideIcon(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return null;
        }

        return name.Trim() switch
        {
            "Code" or "code" => ArcIcons.Code,
            "Terminal" or "terminal" => ArcIcons.Terminal,
            "SquareTerminal" or "square-terminal" => SquareTerminalIcon,
            "Globe" or "globe" => ArcIcons.Globe,
            "Server" or "server" => ArcIcons.Server,
            "Database" or "database" => ArcIcons.Database,
            "Cloud" or "cloud" => ArcIcons.Cloud,
            "Smartphone" or "smartphone" => ArcIcons.Smartphone,
            "Monitor" or "monitor" => ArcIcons.Monitor,
            "Laptop" or "laptop" => LaptopIcon,
            "Cpu" or "cpu" => ArcIcons.Cpu,
            "Bot" or "bot" => BotIcon,
            "Brain" or "brain" => ArcIcons.Brain,
            "Sparkles" or "sparkles" => ArcIcons.Sparkles,
            "Rocket" or "rocket" => RocketIcon,
            "Zap" or "zap" => ArcIcons.Zap,
            "Flame" or "flame" => FlameIcon,
            "Star" or "star" => ArcIcons.Star,
            "Heart" or "heart" => ArcIcons.Heart,
            "Gamepad2" or "gamepad-2" => Gamepad2Icon,
            "Music" or "music" => ArcIcons.Music,
            "Camera" or "camera" => ArcIcons.Camera,
            "BookOpen" or "book-open" => ArcIcons.BookOpen,
            "FileText" or "file-text" => ArcIcons.FileText,
            "Package" or "package" => ArcIcons.Package,
            "Puzzle" or "puzzle" => PuzzleIcon,
            "Wrench" or "wrench" => ArcIcons.Wrench,
            "FlaskConical" or "flask-conical" => FlaskConicalIcon,
            "Shield" or "shield" => ArcIcons.Shield,
            "Leaf" or "leaf" => LeafIcon,
            "Plug" or "plug" => PlugIcon,
            "Blocks" or "blocks" => BlocksIcon,
            "Folder" or "folder" => ArcIcons.Folder,
            "FolderOpen" or "folder-open" => ArcIcons.FolderOpen,
            "Box" or "box" => ArcIcons.Box,
            "Layers" or "layers" => ArcIcons.Layers,
            "Bug" or "bug" => ArcIcons.Bug,
            "Key" or "key" => ArcIcons.Key,
            "Lock" or "lock" => ArcIcons.Lock,
            "Activity" or "activity" => ArcIcons.Activity,
            "Bell" or "bell" => ArcIcons.Bell,
            "Calendar" or "calendar" => ArcIcons.Calendar,
            "Mail" or "mail" => ArcIcons.Mail,
            "MessageSquare" or "message-square" => ArcIcons.MessageSquare,
            "Settings" or "settings" => ArcIcons.Settings,
            "Users" or "users" => ArcIcons.Users,
            "Tag" or "tag" => ArcIcons.Tag,
            "Link2" or "link-2" or "Link" or "link" => ArcIcons.Link2,
            "GitBranch" or "git-branch" => ArcIcons.GitBranch,
            _ => null,
        };
    }

    /// <summary>
    /// Safely loads a cached custom project/device/bot thumbnail image from disk.
    /// Never probes the user's real <c>~/.octopus</c> directory when <see cref="AwAppHost"/> is uninitialized (e.g. unit tests).
    /// </summary>
    public static ImageSource? TryLoadIconImage(string? explicitPath, string? entityId = null)
    {
        var resolvedPath = ResolveIconFilePath(explicitPath, entityId);
        return string.IsNullOrEmpty(resolvedPath) ? null : IconCache.TryLoad(resolvedPath);
    }

    private static string? ResolveIconFilePath(string? explicitPath, string? entityId)
    {
        var dataDir = AwAppHost.IsInitialized ? AwAppHost.TryGetExisting<IAppPaths>()?.DataDirectory : null;

        if (!string.IsNullOrWhiteSpace(explicitPath))
        {
            if (Path.IsPathRooted(explicitPath))
            {
                return explicitPath;
            }

            if (!string.IsNullOrWhiteSpace(dataDir))
            {
                return Path.Combine(dataDir, "project-icons", explicitPath);
            }
        }

        if (!string.IsNullOrWhiteSpace(entityId) && !string.IsNullOrWhiteSpace(dataDir))
        {
            var iconsDir = Path.Combine(dataDir, "project-icons");
            var png = Path.Combine(iconsDir, entityId + ".png");
            if (File.Exists(png))
            {
                return png;
            }

            var jpg = Path.Combine(iconsDir, entityId + ".jpg");
            if (File.Exists(jpg))
            {
                return jpg;
            }

            var webp = Path.Combine(iconsDir, entityId + ".webp");
            if (File.Exists(webp))
            {
                return webp;
            }
        }

        return null;
    }

    /// <summary>Converts a <c>#RRGGBB</c> hex color into <c>#RRGGBBAA</c> with the requested opacity (0..1).</summary>
    public static string WithAlpha(string? hex, double alpha)
    {
        if (string.IsNullOrWhiteSpace(hex))
        {
            return "#6366F124";
        }

        var trimmed = hex.Trim();
        if (trimmed.StartsWith('#') && trimmed.Length == 7)
        {
            var a = (byte)Math.Clamp((int)Math.Round(alpha * 255.0), 0, 255);
            return string.Create(CultureInfo.InvariantCulture, $"{trimmed}{a:X2}");
        }

        if (trimmed.StartsWith('#') && trimmed.Length == 9)
        {
            var a = (byte)Math.Clamp((int)Math.Round(alpha * 255.0), 0, 255);
            return string.Create(CultureInfo.InvariantCulture, $"{trimmed[..7]}{a:X2}");
        }

        return trimmed;
    }

    public static bool IsReducedMotion => ArcThemeManager.MotionLevel == ArcMotionLevel.Reduced;

    public static Div BuildCalmRing(int sizePx = 10)
    {
        var cls = IsReducedMotion ? "octopus-calm-ring reduced-motion" : "octopus-calm-ring";
        return new Div
        {
            Class = cls,
            Style = FormattableString.Invariant($"width:{sizePx}px;height:{sizePx}px;"),
        };
    }

    public static Div BuildCalmPulseDot(bool isWaiting = false)
    {
        var cls = isWaiting ? "octopus-calm-pulse-dot waiting" : "octopus-calm-pulse-dot";
        if (IsReducedMotion)
        {
            cls += " reduced-motion";
        }

        var dot = new Div
        {
            Class = cls,
            Children =
            [
                new Div { Class = "octopus-calm-pulse-halo" },
                new Div { Class = "octopus-calm-pulse-core" },
            ],
        };
        dot.Attributes["data-activity"] = isWaiting ? "waiting" : "working";
        return dot;
    }

    public static Div BuildCalmShimmerBar()
    {
        var cls = IsReducedMotion ? "octopus-calm-shimmer-bar reduced-motion" : "octopus-calm-shimmer-bar";
        var bar = new Div
        {
            Class = cls,
            Children = [new Div { Class = "octopus-calm-shimmer-glow" }],
        };
        bar.Attributes["data-activity"] = "working";
        return bar;
    }

    public static void EnsureRegistered()
    {
        if (Interlocked.Exchange(ref s_registered, 1) == 0)
        {
            AppStyleSheets.RegisterOrUpdate(Css, SourceName);
        }
    }
}
