using System.Text.Json;
using Octopus.Core.Plugins;
using Octopus.Plugins.Manifests;

namespace Octopus.Plugins.Themes;

/// <summary>
/// Reads a color theme file (design/plugins/07-主题.md §3–4.3). Only invalid JSON or an unsupported schema make the whole
/// theme unusable; a bad value only drops that value with a warning, so a theme written for a newer Octopus still works.
/// The same reader checks runtime overrides (<c>theme.setOverrides</c>), which use the same shape.
/// </summary>
public static class ThemeReader
{
    public const int Schema = 1;
    public const double MinFontScale = 0.85;
    public const double MaxFontScale = 1.3;

    /// <summary>Arc design tokens a theme may color (design 07 §3.1). Sizes, spacing, type scale and motion are not here on purpose.</summary>
    public static readonly IReadOnlySet<string> ColorTokens = new HashSet<string>(StringComparer.Ordinal)
    {
        "Background", "Surface", "SurfaceMuted", "SurfaceRaised", "Scrim",
        "Foreground", "TextSecondary", "TextMuted",
        "Border", "BorderStrong", "BorderSubtle",
        "Accent", "AccentStrong", "AccentSubtle", "AccentForeground",
        "ControlOn", "ControlOnSubtle", "ControlThumb", "ControlThumbOn", "ControlTrack", "ControlTrackHover", "ControlGlyph", "ControlFill",
        "Success", "Warning", "Danger", "SuccessSubtle", "WarningSubtle", "DangerSubtle",
        "Series1", "Series2", "Series3", "Series4",
        "Neutral0", "Neutral1", "Neutral2", "Neutral3", "Neutral4", "Neutral5", "Neutral6", "Neutral7", "Neutral8", "Neutral9", "Neutral10", "Neutral11",
        "FocusRing",
    };

    /// <summary>The nine syntax roles of Octopus's code view (<c>SyntaxRole</c>).</summary>
    public static readonly IReadOnlySet<string> SyntaxRoles = new HashSet<string>(StringComparer.Ordinal)
    {
        "comment", "string", "number", "keyword", "type", "function", "property", "tag", "punctuation",
    };

    /// <summary>Octopus's own semantic colors (design 07 §3.4). <c>project.&lt;name&gt;</c> is matched by prefix.</summary>
    public static readonly IReadOnlySet<string> AppColorKeys = new HashSet<string>(StringComparer.Ordinal)
    {
        "git.added", "git.modified", "git.deleted", "git.renamed", "git.untracked", "git.conflict",
        "diff.addedBackground", "diff.removedBackground", "diff.addedForeground", "diff.removedForeground",
        "agent.working", "agent.waiting", "agent.done", "agent.error",
        "search.match", "link",
    };

    /// <summary>
    /// Fine-grained VS Code-style workbench surface and chrome color tokens. Unset keys automatically inherit from the
    /// corresponding coarse Arc design token so existing themes need zero changes.
    /// </summary>
    public static readonly IReadOnlySet<string> WorkbenchColorKeys = new HashSet<string>(StringComparer.Ordinal)
    {
        "window.background",
        "activityBar.background", "activityBar.border",
        "sideBar.background", "sideBar.border", "sideBar.foreground",
        "panel.background", "panel.border",
        "workspace.background", "workspace.border",
        "titleBar.background",
        "tab.activeBackground", "tab.activeBorder", "tab.hoverBackground", "tab.inactiveForeground",
        "list.hoverBackground", "list.activeSelectionBackground", "list.activeSelectionForeground",
        "statusBar.background", "statusBar.foreground", "statusBar.border",
        "splitter.background",
        "composer.background", "composer.border", "composer.focusBorder",
        "capsule.background", "capsule.border",
        "input.background", "input.border",
        "tooltip.background", "tooltip.border",
        "overlay.background",
        "settings.background", "settings.sideBarBackground",
        "button.primaryBackground", "button.primaryForeground",
    };

    private static readonly string[] KnownTopLevel =
    [
        "$schema", "schema", "name", "appearance", "accent", "corners", "density", "fontScale",
        "colors", "workbench", "controls", "terminal", "syntax", "app", "fonts", "chrome", "effects",
    ];

    public sealed record Result(ThemeDefinition? Theme, IReadOnlyList<ManifestIssue> Issues)
    {
        public bool IsUsable => Theme is not null;
    }

    /// <summary>Reads a theme file from disk (size cap 1 MB).</summary>
    public static Result ReadFile(string path)
    {
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists) return Fail("the theme file does not exist");
            if (info.Length > PluginApi.MaxManifestBytes) return Fail("the theme file is larger than 1 MB");
            return Parse(File.ReadAllText(path), fromFile: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return Fail($"the theme file cannot be read: {e.Message}");
        }
    }

    public static Result Parse(string json) => Parse(json, fromFile: false);

    private static Result Parse(string json, bool fromFile)
    {
        var log = new IssueLog();
        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(json, new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true, MaxDepth = 32 });
        }
        catch (JsonException e)
        {
            return Fail($"is not valid JSON (line {e.LineNumber + 1}): {e.Message}");
        }
        using (document)
        {
            if (document.RootElement.ValueKind != JsonValueKind.Object) return Fail("must be a JSON object");
            var root = new ManifestObject(document.RootElement, "$", log);
            root.WarnUnknown(KnownTopLevel);
            var schema = root.Integer("schema") ?? Schema;
            if (schema != Schema)
            {
                log.Error(root.At("schema"), $"schema {schema} is not supported; this version of Octopus reads schema {Schema}");
                return new Result(null, log.Issues);
            }
            var theme = Read(root, fromFile);
            // Values are problems of the file, never reasons to drop the whole theme: report them as warnings.
            var issues = log.Issues.Select(i => i with { Severity = IssueSeverity.Warning }).ToList();
            AppearanceSanity(theme, issues);
            return new Result(theme, issues);
        }
    }

    private static Result Fail(string message) => new(null, [new ManifestIssue(IssueSeverity.Error, "$", message)]);

    private static ThemeDefinition Read(ManifestObject root, bool fromFile)
    {
        var appearance = root.String("appearance") switch
        {
            null => null,
            "light" => ThemeAppearance.Light,
            "dark" => ThemeAppearance.Dark,
            var other => Ignore<ThemeAppearance?>(root, "appearance", $"\"{other}\" must be \"light\" or \"dark\"", null),
        };
        var density = root.String("density") switch
        {
            null => null,
            "compact" => ThemeDensity.Compact,
            "standard" => ThemeDensity.Standard,
            "comfortable" => ThemeDensity.Comfortable,
            var other => Ignore<ThemeDensity?>(root, "density", $"\"{other}\" must be compact, standard or comfortable", null),
        };
        var fonts = root.Object("fonts");
        fonts?.WarnUnknown("ui", "mono");
        return new ThemeDefinition
        {
            Name = root.String("name"),
            Appearance = appearance,
            Accent = Color(root, "accent"),
            Corners = Number(root, "corners", 0, 1),
            Density = density,
            FontScale = Number(root, "fontScale", MinFontScale, MaxFontScale),
            Colors = ColorMap(root.Object("colors"), name => ColorTokens.Contains(name), "is not a design token a theme can change"),
            Workbench = ColorMap(root.Object("workbench"), name => WorkbenchColorKeys.Contains(name), "is not a workbench color token"),
            Controls = ReadControls(root.Object("controls")),
            Terminal = ReadTerminal(root.Object("terminal")),
            Syntax = ColorMap(root.Object("syntax"), name => SyntaxRoles.Contains(name), "is not a syntax role"),
            App = ColorMap(root.Object("app"), name => AppColorKeys.Contains(name) || (name.StartsWith("project.", StringComparison.Ordinal) && name.Length > 8),
                "is not an Octopus color"),
            UiFont = fonts?.String("ui"),
            MonoFont = fonts?.String("mono"),
            Chrome = ReadChrome(root.Object("chrome")),
            Effects = ReadEffects(root.Object("effects"), fromFile),
        };
    }

    private static ThemeChrome? ReadChrome(ManifestObject? obj)
    {
        if (obj is not { } chrome) return null;
        chrome.WarnUnknown("layout", "islandMargin", "islandRadius", "tabStyle", "composerRadius", "rowRadius", "inputStyle", "statusBarStyle");

        var layout = chrome.String("layout") switch
        {
            null or "docked" => ThemeChromeLayout.Docked,
            "floating-islands" => ThemeChromeLayout.FloatingIslands,
            var other => Ignore(chrome, "layout", $"\"{other}\" must be docked or floating-islands", ThemeChromeLayout.Docked),
        };
        var tabStyle = chrome.String("tabStyle") switch
        {
            null or "default" => ThemeTabStyle.Default,
            "pill" => ThemeTabStyle.Pill,
            "underline" => ThemeTabStyle.Underline,
            var other => Ignore(chrome, "tabStyle", $"\"{other}\" must be default, pill or underline", ThemeTabStyle.Default),
        };
        var inputStyle = chrome.String("inputStyle") switch
        {
            null or "default" => ThemeInputStyle.Default,
            "pill" => ThemeInputStyle.Pill,
            var other => Ignore(chrome, "inputStyle", $"\"{other}\" must be default or pill", ThemeInputStyle.Default),
        };
        var statusBarStyle = chrome.String("statusBarStyle") switch
        {
            null or "docked" => ThemeStatusBarStyle.Docked,
            "floating" => ThemeStatusBarStyle.Floating,
            var other => Ignore(chrome, "statusBarStyle", $"\"{other}\" must be docked or floating", ThemeStatusBarStyle.Docked),
        };

        return new ThemeChrome(
            layout,
            Number(chrome, "islandMargin", 0, 16),
            Number(chrome, "islandRadius", 0, 24),
            tabStyle,
            Number(chrome, "composerRadius", 4, 28),
            Number(chrome, "rowRadius", 0, 16),
            inputStyle,
            statusBarStyle);
    }

    private static T Ignore<T>(ManifestObject obj, string name, string message, T value)
    {
        obj.Log.Warn(obj.At(name), $"{message}; ignored");
        return value;
    }

    private static string? Color(ManifestObject obj, string name)
    {
        var text = obj.String(name);
        if (text is null) return null;
        if (ThemeColor.TryParse(text, out var color)) return color.ToString();
        obj.Log.Warn(obj.At(name), $"\"{text}\" is not a color (#RRGGBB or #RRGGBBAA); ignored");
        return null;
    }

    /// <summary>A number clamped into its range (a value outside it is pulled in, with a warning).</summary>
    private static double? Number(ManifestObject obj, string name, double min, double max)
    {
        if (obj.Raw(name) is not { } value) return null;
        if (value.ValueKind != JsonValueKind.Number)
        {
            obj.Log.Warn(obj.At(name), "must be a number; ignored");
            return null;
        }
        if (!value.TryGetDouble(out var number) || !double.IsFinite(number))
        {
            obj.Log.Warn(obj.At(name), "must be a finite number; ignored");
            return null;
        }
        if (number < min || number > max)
        {
            obj.Log.Warn(obj.At(name), $"{number} is outside {min}–{max}; clamped");
            return Math.Clamp(number, min, max);
        }
        return number;
    }

    private static IReadOnlyDictionary<string, string> ColorMap(ManifestObject? obj, Func<string, bool> allowed, string unknownMessage)
    {
        Dictionary<string, string> map = [with(StringComparer.Ordinal)];
        if (obj is not { } block) return map;
        foreach (var (name, _) in block.Properties())
        {
            if (!allowed(name))
            {
                block.Log.Warn(block.At(name), $"{unknownMessage}; ignored");
                continue;
            }
            if (Color(block, name) is { } color) map[name] = color;
        }
        return map;
    }

    /// <summary>Control tokens: only color values are accepted (sizes and spacing are not a theme's business).</summary>
    private static IReadOnlyDictionary<string, IReadOnlyDictionary<string, string>> ReadControls(ManifestObject? obj)
    {
        var controls = new Dictionary<string, IReadOnlyDictionary<string, string>>(StringComparer.Ordinal);
        if (obj is not { } block) return controls;
        foreach (var (control, value) in block.Properties())
        {
            if (value.ValueKind != JsonValueKind.Object)
            {
                block.Log.Warn(block.At(control), "must be an object of token → color; ignored");
                continue;
            }
            var tokens = ColorMap(block.Object(control), _ => true, "");
            if (tokens.Count > 0) controls[control] = tokens;
        }
        return controls;
    }

    private static TerminalColors? ReadTerminal(ManifestObject? obj)
    {
        if (obj is not { } terminal) return null;
        terminal.WarnUnknown("foreground", "background", "cursor", "selection", "ansi");
        IReadOnlyList<string>? ansi = null;
        if (terminal.Has("ansi"))
        {
            var list = terminal.Strings("ansi");
            var parsed = list.Select(text => ThemeColor.TryParse(text, out var c) ? c.ToString() : null).ToList();
            if (list.Count != 16 || parsed.Any(c => c is null))
            {
                terminal.Log.Warn(terminal.At("ansi"), "must be exactly 16 colors; the terminal section is ignored");
                return null;
            }
            ansi = parsed!;
        }
        return new TerminalColors(Color(terminal, "foreground"), Color(terminal, "background"), Color(terminal, "cursor"), Color(terminal, "selection"), ansi);
    }

    private static ThemeEffects? ReadEffects(ManifestObject? obj, bool fromFile)
    {
        if (obj is not { } effects) return null;
        effects.WarnUnknown("inputGlow", "chromeGlow", "ambientGrid", "hudCorners", "glass", "mascot", "composerSnow");

        InputGlowEffect? inputGlow = null;
        if (effects.Object("inputGlow") is { } glow)
        {
            glow.WarnUnknown("style", "colors", "intensity", "accelerateOnAgentWorking");
            var style = glow.String("style") switch
            {
                null or "orbit" => InputGlowStyle.Orbit,
                "pulse" => InputGlowStyle.Pulse,
                "static" => InputGlowStyle.Static,
                "focus" => InputGlowStyle.Focus,
                var other => Ignore(glow, "style", $"\"{other}\" must be orbit, pulse, static or focus", InputGlowStyle.Orbit),
            };
            var colors = new List<string>();
            foreach (var raw in glow.Strings("colors"))
            {
                if (ThemeColor.TryParse(raw, out var parsed)) colors.Add(parsed.ToString());
                else glow.Log.Warn(glow.At("colors"), $"\"{raw}\" is not a color (#RRGGBB or #RRGGBBAA); ignored");
            }
            var intensity = Number(glow, "intensity", 0.0, 1.2) ?? 0.65;
            var accelerate = glow.Bool("accelerateOnAgentWorking", fallback: true);
            inputGlow = new InputGlowEffect(style, colors, intensity, accelerate);
        }

        ChromeGlowEffect? chromeGlow = null;
        if (effects.Object("chromeGlow") is { } chrome)
        {
            chrome.WarnUnknown("tabBeam", "railEnergyPillar", "titlebarLaserLine", "specularCardTopEdge", "statusBeaconPulse");
            chromeGlow = new ChromeGlowEffect(
                chrome.Bool("tabBeam"),
                chrome.Bool("railEnergyPillar"),
                chrome.Bool("titlebarLaserLine"),
                chrome.Bool("specularCardTopEdge"),
                chrome.Bool("statusBeaconPulse"));
        }

        AmbientGridEffect? ambientGrid = null;
        if (effects.Object("ambientGrid") is { } grid)
        {
            grid.WarnUnknown("pattern", "opacity");
            var pattern = grid.String("pattern") switch
            {
                null or "grid" => "grid",
                "dots" => "dots",
                var other => Ignore(grid, "pattern", $"\"{other}\" must be grid or dots", "grid"),
            };
            var opacity = Number(grid, "opacity", 0.0, 0.25) ?? 0.05;
            ambientGrid = new AmbientGridEffect(pattern, opacity);
        }

        MascotEffect? mascot = null;
        if (effects.Object("mascot") is { } pet)
        {
            pet.WarnUnknown("lottie", "size", "tint", "placement", "idleSpeed", "workingSpeed", "opacity");
            var lottie = pet.String("lottie");
            if (!fromFile)
            {
                effects.Log.Warn(effects.At("mascot"), "mascot requires a theme file directory; ignored in JSON overrides");
            }
            else if (string.IsNullOrWhiteSpace(lottie) || Path.IsPathRooted(lottie)
                || !string.Equals(Path.GetExtension(lottie), ".json", StringComparison.OrdinalIgnoreCase))
            {
                pet.Log.Warn(pet.At("lottie"), "must be a relative .json path; mascot ignored");
            }
            else
            {
                var placement = pet.String("placement") switch
                {
                    null or "composer-top-right" => "composer-top-right",
                    "composer-top-left" => "composer-top-left",
                    var other => Ignore(pet, "placement", $"\"{other}\" must be composer-top-right or composer-top-left", "composer-top-right"),
                };
                mascot = new MascotEffect(lottie, Number(pet, "size", 24, 96) ?? 44,
                    Color(pet, "tint"), placement, Number(pet, "idleSpeed", 0, 4) ?? 0.6,
                    Number(pet, "workingSpeed", 0, 4) ?? 1.6, Number(pet, "opacity", 0, 1) ?? 1);
            }
        }

        ComposerSnowEffect? composerSnow = null;
        if (effects.Object("composerSnow") is { } snow)
        {
            snow.WarnUnknown("enabled", "density", "fallSpeed", "driftHeight", "skyHeight", "frostIntensity", "wind", "opacity", "snowColor", "frostColor");
            composerSnow = new ComposerSnowEffect(
                snow.Bool("enabled", fallback: true),
                Number(snow, "density", 0.0, 1.0) ?? 0.65,
                Number(snow, "fallSpeed", 0.0, 3.0) ?? 1.0,
                Number(snow, "driftHeight", 0.0, 14.0) ?? 6.5,
                Number(snow, "skyHeight", 24.0, 160.0) ?? 88.0,
                Number(snow, "frostIntensity", 0.0, 1.0) ?? 0.75,
                Number(snow, "wind", -1.0, 1.0) ?? 0.2,
                Number(snow, "opacity", 0.0, 1.0) ?? 1.0,
                Color(snow, "snowColor"),
                Color(snow, "frostColor"));
        }

        var hudCorners = effects.Bool("hudCorners");
        var glass = ReadGlass(effects.Object("glass"));
        if (inputGlow is null && chromeGlow is null && ambientGrid is null && !hudCorners && glass is null && mascot is null && composerSnow is null) return null;
        return new ThemeEffects(inputGlow, chromeGlow, ambientGrid, hudCorners, glass, mascot, composerSnow);
    }

    private static GlassEffect? ReadGlass(ManifestObject? obj)
    {
        if (obj is not { } glass) return null;
        glass.WarnUnknown("backdrop", "material", "tintOpacity", "workspaceOpacity", "terminalOpacity",
            "specularRim", "frostNoiseOpacity", "fallbackMesh", "agentIridescentShimmer");

        var backdrop = glass.String("backdrop") switch
        {
            null or "vibrancy" => GlassBackdropKind.Vibrancy,
            "acrylic" => GlassBackdropKind.Acrylic,
            "mica" => GlassBackdropKind.Mica,
            "simulated" => GlassBackdropKind.Simulated,
            "none" => GlassBackdropKind.None,
            var other => Ignore(glass, "backdrop", $"\"{other}\" must be vibrancy, acrylic, mica, simulated or none", GlassBackdropKind.Vibrancy),
        };
        var material = glass.String("material") switch
        {
            null or "liquid" => GlassMaterialKind.Liquid,
            "sidebar" => GlassMaterialKind.Sidebar,
            "underWindow" => GlassMaterialKind.UnderWindow,
            "hud" => GlassMaterialKind.Hud,
            var other => Ignore(glass, "material", $"\"{other}\" must be liquid, sidebar, underWindow or hud", GlassMaterialKind.Liquid),
        };

        var tintOpacity = Number(glass, "tintOpacity", 0.30, 0.96) ?? 0.56;
        var workspaceOpacity = Number(glass, "workspaceOpacity", 0.55, 1.0) ?? 0.78;
        var terminalOpacity = Number(glass, "terminalOpacity", 0.70, 1.0) ?? 0.88;
        var frostNoiseOpacity = Number(glass, "frostNoiseOpacity", 0.0, 0.12) ?? 0.028;
        var fallbackMesh = glass.Bool("fallbackMesh", fallback: true);
        var agentShimmer = glass.Bool("agentIridescentShimmer", fallback: true);

        GlassSpecularRimEffect? specularRim = null;
        if (glass.Object("specularRim") is { } rim)
        {
            rim.WarnUnknown("enabled", "intensity", "pointerFollow");
            var enabled = rim.Bool("enabled", fallback: true);
            var intensity = Number(rim, "intensity", 0.0, 1.0) ?? 0.72;
            var pointerFollow = rim.Bool("pointerFollow", fallback: true);
            specularRim = new GlassSpecularRimEffect(enabled, intensity, pointerFollow);
        }
        else if (!glass.Has("specularRim"))
        {
            specularRim = new GlassSpecularRimEffect();
        }

        return new GlassEffect(
            backdrop,
            material,
            tintOpacity,
            workspaceOpacity,
            terminalOpacity,
            specularRim,
            frostNoiseOpacity,
            fallbackMesh,
            agentShimmer);
    }

    /// <summary>A "dark" theme whose background is lighter than its text is almost certainly mislabeled.</summary>
    private static void AppearanceSanity(ThemeDefinition theme, List<ManifestIssue> issues)
    {
        if (theme.Appearance is not { } appearance
            || !theme.Colors.TryGetValue("Background", out var bgText) || !theme.Colors.TryGetValue("Foreground", out var fgText)
            || !ThemeColor.TryParse(bgText, out var bg) || !ThemeColor.TryParse(fgText, out var fg))
        {
            return;
        }
        var backgroundIsLighter = bg.Luminance > fg.Luminance;
        if (appearance == ThemeAppearance.Dark && backgroundIsLighter || appearance == ThemeAppearance.Light && !backgroundIsLighter)
        {
            issues.Add(new ManifestIssue(IssueSeverity.Warning, "$.appearance",
                $"the theme says \"{appearance.ToString().ToLowerInvariant()}\" but its background is {(backgroundIsLighter ? "lighter" : "darker")} than its text"));
        }
    }
}
