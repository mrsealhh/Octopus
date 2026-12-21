using Octopus.Core.Plugins;

namespace Octopus.Plugins;

/// <summary>Fixed facts about the plugin API and plugin engine this build of Octopus offers.</summary>
public static class PluginApi
{
    /// <summary>
    /// Major version of the plugin API. 0 while the API is a preview (until the end of P3); manifests asking for a
    /// higher version need a newer Octopus (design/plugins/10-分期与风险.md §4).
    /// </summary>
    public const int CurrentVersion = 0;

    /// <summary>The oldest API major version still accepted.</summary>
    public const int MinimumVersion = 0;

    /// <summary>
    /// Independent semantic version of the Octopus Plugin Engine, decoupled from the desktop app's release version.
    /// Bump minor when adding backwards-compatible plugin APIs/contributions, major on breaking engine changes.
    /// <list type="bullet">
    /// <item><c>1.0.0</c>: Initial Jaunt engine (commands, views, editors, panels, indicators, themes, fs/net/process).</item>
    /// <item><c>2.0.0</c>: Workbench layouts/statusBar/menus, live session telemetry, terminal selection/independent themes,
    /// hosted JS MCP tools (<c>mcp.tools</c>), external/dynamic MCP servers, agent launch/context/approval hooks, session control, bundled skills.</item>
    /// <item><c>2.1.0</c>: Project groups and built-in project icon metadata.</item>
    /// <item><c>2.2.0</c>: Host-managed external binaries (<c>contributes.binaries</c>, <c>process.binaries</c>), supervised long-lived child processes (<c>process.spawn</c>), and <c>ui.qrCode</c>/<c>ui.image</c> components.</item>
    /// <item><c>2.3.0</c>: Notification replacement/persistence options and <c>notifications.dismiss</c>.</item>
    /// <item><c>2.4.0</c>: Dialog sizing options (<c>width</c>, <c>height</c>, <c>maxHeight</c>) on <c>ui.showDialog</c>.</item>
    /// <item><c>2.5.0</c>: Built-in code editor primitives (<c>textEditor</c> documents, decorations, gutter markers, ViewZones),
    /// Git structured hunks/object reader/change events (<c>git.show</c>, <c>git.diffHunks</c>, <c>git.onDidChange</c>, <c>octopus.git.stageHunk</c>),
    /// and workspace <c>decorations.*</c> host integration.</item>
    /// <item><c>2.6.0</c>: Sandboxed <c>webview</c> renderer for views/panels/editors, interactive <c>ui.canvas</c> and layout props,
    /// unified workbench <c>slots</c> (<c>contributes.slots</c>), custom file editors (<c>editors.register</c> + <c>document.*</c>),
    /// and live <c>terminals.*</c> host integration.</item>
    /// <item><c>2.7.0</c>: Built-in <c>octopus.*</c> command catalog, <c>context.*</c> keys and <c>contributes.keybindings</c>,
    /// circuit-broken pipeline interceptors (<c>textEditor.onWillSave</c>, <c>composer.onWillSendPrompt</c>, <c>agents.registerToolMiddleware</c>),
    /// and cross-plugin service interop (<c>plugins.exports</c> + <c>extensionDependencies</c>).</item>
    /// <item><c>2.8.0</c>: Reactive <c>context.*</c> keys in <c>contributes.panels[].when</c>, reserved clickable editor gutter columns
    /// (<c>gutter.reserveColumn</c> + <c>arrow</c> shape + empty-line <c>onDidClickGutter</c>), <c>workspace.openFile</c> line/column navigation,
    /// project <c>runConfigurations</c>, and rich <c>ui.tree</c> (icons, detail, badges, <c>onExpand</c>).</item>
    /// <item><c>2.9.0</c>: Background project creation within pre-authorized writable roots (<c>projects.authorizedRoots</c>,
    /// <c>projects.createInAuthorizedRoot</c>) and independent-permission project-bound Bot templates/binding (<c>bots.templates</c>,
    /// <c>bots.bindProject</c> requiring <c>bots: "write"</c> + <c>projectAdmin</c>).</item>
    /// </list>
    /// </summary>
    public static readonly SemanticVersion CurrentEngineVersion = new(2, 9, 0);

    /// <summary>The oldest plugin engine version still supported.</summary>
    public static readonly SemanticVersion MinimumEngineVersion = new(1, 0, 0);

    public const int ManifestSchema = 1;
    public const string ManifestFileName = "plugin.json";
    public const string PackageExtension = ".octoplugin";

    /// <summary>A manifest larger than this is not read.</summary>
    public const int MaxManifestBytes = 1024 * 1024;
}

/// <summary>The host versions a plugin is checked against: plugin API major, app version, and dedicated plugin engine version.</summary>
public sealed record PluginHostInfo(int ApiVersion, SemanticVersion AppVersion, SemanticVersion EngineVersion)
{
    public PluginHostInfo(int apiVersion, SemanticVersion appVersion)
        : this(apiVersion, appVersion, PluginApi.CurrentEngineVersion)
    {
    }

    public static PluginHostInfo Current(SemanticVersion appVersion) =>
        new(PluginApi.CurrentVersion, appVersion, PluginApi.CurrentEngineVersion);
}

/// <summary>
/// Authoritative compatibility gate shared by <see cref="Catalog.PluginCatalog"/> and <see cref="Packages.PluginInstaller"/>
/// so incompatible plugins are rejected both at install time and when scanning installed/dev packages.
/// </summary>
public static class PluginCompatibility
{
    /// <summary>Returns null when <paramref name="manifest"/> is compatible with <paramref name="host"/>; otherwise an actionable reason.</summary>
    public static string? Check(PluginManifest manifest, PluginHostInfo host)
    {
        if (manifest.Engines.Api > host.ApiVersion)
        {
            return $"needs plugin API {manifest.Engines.Api}; this version of Octopus offers API {host.ApiVersion}. Update Octopus.";
        }
        if (manifest.Engines.Api < PluginApi.MinimumVersion)
        {
            return $"was written for plugin API {manifest.Engines.Api}, which this version of Octopus no longer supports.";
        }
        if (manifest.Engines.Engine is { Length: > 0 } engineSpec)
        {
            if (!VersionRange.TryParse(engineSpec, out var engineRange))
            {
                return $"declares an invalid plugin engine range \"{engineSpec}\".";
            }
            if (!engineRange.Contains(host.EngineVersion))
            {
                return $"needs plugin engine {engineSpec}; this Octopus provides plugin engine {host.EngineVersion}. Update Octopus or install a compatible plugin version.";
            }
        }
        if (manifest.Engines.Octopus is { Length: > 0 } appSpec && VersionRange.TryParse(appSpec, out var appRange) && !appRange.Contains(host.AppVersion))
        {
            return $"needs Octopus {appSpec}; this is {host.AppVersion}.";
        }
        return null;
    }
}
