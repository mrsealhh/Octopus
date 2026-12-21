using Octopus.Core.Plugins;
using Octopus.Core.Settings;
using Octopus.Plugins.Manifests;
using Xunit;

namespace Octopus.Plugins.Tests;

public sealed class WorkbenchAndTelemetryExtensionTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("octopus-workbench-ext-").FullName;

    public void Dispose()
    {
        try { Directory.Delete(_root, true); } catch (IOException) { }
    }

    [Fact]
    public void ManifestReader_Parses_SidebarLayouts_StatusBar_LayoutPresets_And_ProjectContextMenus()
    {
        var manifest = """
            {
              "schema": 1,
              "id": "acme.codex-workbench",
              "name": "Codex Workbench",
              "version": "1.0.0",
              "description": "Custom sidebar layout, status bar item, layout preset and project menu.",
              "publisher": "acme",
              "engines": { "api": 0 },
              "main": "main.js",
              "permissions": { "projects": "read" },
              "contributes": {
                "commands": [
                  {
                    "id": "acme.codex-workbench.openSandbox",
                    "title": "Start OpenSandbox",
                    "icon": "lucide:box",
                    "localized": { "zh-CN": { "title": "启动 OpenSandbox 容器" } }
                  }
                ],
                "menus": {
                  "sidebar/project/context": [
                    { "command": "acme.codex-workbench.openSandbox", "group": "sandbox", "order": 10 }
                  ]
                },
                "sidebarLayouts": [
                  {
                    "id": "acme.codex-workbench.nav",
                    "title": "Minimal Tree",
                    "description": "Single-column custom project navigation.",
                    "icon": "lucide:panel-left",
                    "hideActivityBar": true,
                    "localized": { "zh-CN": { "title": "极简项目树" } }
                  }
                ],
                "statusBar": [
                  {
                    "id": "acme.codex-workbench.tps",
                    "title": "Live TPS",
                    "icon": "lucide:zap",
                    "alignment": "left",
                    "order": 15
                  },
                  {
                    "id": "acme.codex-workbench.sync",
                    "title": "Sync Status",
                    "alignment": "right",
                    "order": 20
                  }
                ],
                "layoutPresets": [
                  {
                    "id": "acme.codex-workbench.zen",
                    "title": "Zen Codex",
                    "description": "Hide rail and use custom sidebar layout.",
                    "showActivityBar": false,
                    "sidebarMode": "plugin:acme.codex-workbench.nav",
                    "showRightPanel": false,
                    "showStatusBar": true,
                    "sidebarSections": ["projects", "recent"]
                  }
                ]
              }
            }
            """;

        var dir = Package.Write(Path.Combine(_root, "acme.codex-workbench"), manifest, ("main.js", "export function activate() {}"));
        var result = PluginManifestReader.ReadPackage(dir, PluginSource.File, requireDirectoryName: true);

        Assert.True(result.IsValid, string.Join("\n", result.Issues));
        Assert.Empty(result.Issues);

        var c = result.Manifest!.Contributes;
        Assert.False(c.IsDeclarativeOnly);

        var layout = Assert.Single(c.SidebarLayouts);
        Assert.Equal("acme.codex-workbench.nav", layout.Id);
        Assert.True(layout.HideActivityBar);
        Assert.Equal("极简项目树", layout.Localized.Pick("zh-CN", "title"));

        Assert.Equal(2, c.StatusBar.Count);
        Assert.Equal(StatusBarAlignment.Left, c.StatusBar[0].Alignment);
        Assert.Equal(15, c.StatusBar[0].Order);
        Assert.Equal(StatusBarAlignment.Right, c.StatusBar[1].Alignment);

        var preset = Assert.Single(c.LayoutPresets);
        Assert.Equal("acme.codex-workbench.zen", preset.Id);
        Assert.False(preset.ShowActivityBar);
        Assert.Equal(SidebarLayoutModes.ForPlugin("acme.codex-workbench.nav"), preset.SidebarMode);
        Assert.Equal(["projects", "recent"], preset.SidebarSections);

        var projectMenu = Assert.Single(c.Menus["sidebar/project/context"]);
        Assert.Equal("acme.codex-workbench.openSandbox", projectMenu.Command);
        Assert.Equal(10, projectMenu.Order);
    }

    [Fact]
    public void Builtin_SessionTelemetry_PluginManifest_IsValid()
    {
        var repoRoot = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", ".."));
        var pluginDir = Path.Combine(repoRoot, "src", "Octopus.App", "BuiltinPlugins", "octopus.session-telemetry");
        Assert.True(Directory.Exists(pluginDir), $"Expected builtin plugin directory at {pluginDir}");

        var result = PluginManifestReader.ReadPackage(pluginDir, PluginSource.Builtin, requireDirectoryName: true);

        Assert.True(result.IsValid, string.Join("\n", result.Issues));
        Assert.Empty(result.Issues);
        Assert.Equal("octopus.session-telemetry", result.Manifest!.Id);
        Assert.True(result.Manifest.Builtin);
        Assert.Contains("onStartup", result.Manifest.Activation);

        var statusItem = Assert.Single(result.Manifest.Contributes.StatusBar);
        Assert.Equal("octopus.session-telemetry.metrics", statusItem.Id);

        // Regression: ui.badge takes the text as its first argument; passing an object renders "[object Object]".
        var mainJs = File.ReadAllText(Path.Combine(pluginDir, "main.js"));
        Assert.DoesNotContain("ui.badge({", mainJs, StringComparison.Ordinal);
        Assert.Equal(StatusBarAlignment.Left, statusItem.Alignment);
        Assert.Equal(10, statusItem.Order);
        Assert.Equal(4, result.Manifest.Contributes.Configuration.Count);
    }
}
