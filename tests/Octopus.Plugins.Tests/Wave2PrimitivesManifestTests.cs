using Octopus.Core.Plugins;
using Octopus.Plugins.Manifests;
using Octopus.Plugins.Runtime.Modules;
using Xunit;

namespace Octopus.Plugins.Tests;

public sealed class Wave2PrimitivesManifestTests : IDisposable
{
    private readonly string _pkgDir = Directory.CreateTempSubdirectory("octopus-w2-manifest-").FullName;

    public void Dispose()
    {
        try { Directory.Delete(_pkgDir, recursive: true); } catch (IOException) { }
    }

    [Fact]
    public void EngineVersion_And_HostCapabilities_Expose_Wave2_Primitives()
    {
        Assert.True(PluginApi.CurrentEngineVersion >= new SemanticVersion(2, 6, 0));
        Assert.Contains("ui.webview", EnvModule.HostCapabilities);
        Assert.Contains("ui.canvas", EnvModule.HostCapabilities);
        Assert.Contains("editors.custom", EnvModule.HostCapabilities);
        Assert.Contains("slots.v1", EnvModule.HostCapabilities);
        Assert.Contains("terminals.v1", EnvModule.HostCapabilities);
    }

    [Fact]
    public void ManifestReader_Parses_WebviewRenderer_Slots_Permissions_And_OnSlot_Activation()
    {
        Directory.CreateDirectory(Path.Combine(_pkgDir, "web"));
        File.WriteAllText(Path.Combine(_pkgDir, "main.js"), "export function activate() {}");
        File.WriteAllText(Path.Combine(_pkgDir, "web", "view.html"), "<html><body>view</body></html>");
        File.WriteAllText(Path.Combine(_pkgDir, "web", "panel.html"), "<html><body>panel</body></html>");
        File.WriteAllText(Path.Combine(_pkgDir, "web", "editor.html"), "<html><body>editor</body></html>");

        var manifestJson = """
            {
              "schema": 1,
              "id": "acme.wave2",
              "name": "Wave 2 Demo",
              "version": "1.0.0",
              "engines": { "api": 0, "engine": ">=2.6.0" },
              "main": "main.js",
              "activation": ["onSlot:file.header.actions", "onTerminal"],
              "permissions": {
                "webview": true,
                "terminal": ["read", "write", "create"]
              },
              "contributes": {
                "views": [
                  { "id": "acme.wave2.graph", "title": "Graph", "renderer": "webview", "entry": "web/view.html" }
                ],
                "panels": [
                  { "id": "acme.wave2.panel", "title": "Inspector", "renderer": "webview", "entry": "web/panel.html" }
                ],
                "editors": [
                  { "id": "acme.wave2.editor", "title": "CSV", "selector": ["*.csv"], "access": "readwrite", "renderer": "webview", "entry": "web/editor.html" }
                ],
                "slots": [
                  { "id": "acme.wave2.headerBtn", "slot": "file.header.actions", "order": 15 }
                ]
              }
            }
            """;

        var result = PluginManifestReader.Parse(manifestJson, _pkgDir, PluginSource.Dev);
        Assert.True(result.IsValid, string.Join("\n", result.Issues));
        Assert.Empty(result.Issues);

        var m = result.Manifest!;
        Assert.False(m.Contributes.IsDeclarativeOnly);
        Assert.Contains("onSlot:file.header.actions", m.Activation);
        Assert.Contains(m.Permissions.Requests, r => r.Key == "webview" && r.Risk == PermissionRisk.Medium);
        Assert.Contains(m.Permissions.Requests, r => r.Key == "terminal.read" && r.Risk == PermissionRisk.High);

        var view = Assert.Single(m.Contributes.Views);
        Assert.Equal(ViewRendererKind.Webview, view.Renderer);
        Assert.Equal("web/view.html", view.Entry);

        var panel = Assert.Single(m.Contributes.Panels);
        Assert.Equal(ViewRendererKind.Webview, panel.Renderer);
        Assert.Equal("web/panel.html", panel.Entry);

        var editor = Assert.Single(m.Contributes.Editors);
        Assert.Equal(ViewRendererKind.Webview, editor.Renderer);
        Assert.Equal("web/editor.html", editor.Entry);
        Assert.Equal(FileAccessKind.ReadWrite, editor.Access);

        var slot = Assert.Single(m.Contributes.Slots);
        Assert.Equal("acme.wave2.headerBtn", slot.Id);
        Assert.Equal("file.header.actions", slot.Slot);
        Assert.Equal(15, slot.Order);
    }

    [Fact]
    public void ManifestReader_Rejects_Webview_MissingEntry_Or_PathTraversal()
    {
        File.WriteAllText(Path.Combine(_pkgDir, "main.js"), "export function activate() {}");

        var missingEntry = """
            {
              "schema": 1,
              "id": "acme.badwv",
              "name": "Bad Webview",
              "version": "1.0.0",
              "engines": { "api": 0 },
              "main": "main.js",
              "contributes": {
                "views": [
                  { "id": "acme.badwv.v1", "title": "V1", "renderer": "webview" },
                  { "id": "acme.badwv.v2", "title": "V2", "renderer": "webview", "entry": "../escape.html" }
                ]
              }
            }
            """;

        var result = PluginManifestReader.Parse(missingEntry, _pkgDir, PluginSource.Dev);
        Assert.False(result.IsValid);
        Assert.Empty(result.Manifest!.Contributes.Views);
        Assert.Contains(result.Issues, i => i.Severity == IssueSeverity.Error && i.Path.Contains("entry", StringComparison.Ordinal));
    }

    [Fact]
    public void ManifestReader_Warns_On_UnknownSlotName_Without_Failing()
    {
        File.WriteAllText(Path.Combine(_pkgDir, "main.js"), "export function activate() {}");
        var json = """
            {
              "schema": 1,
              "id": "acme.future",
              "name": "Future Slot",
              "version": "1.0.0",
              "engines": { "api": 0 },
              "main": "main.js",
              "contributes": {
                "slots": [
                  { "id": "acme.future.s1", "slot": "future.slot.v9" }
                ]
              }
            }
            """;

        var result = PluginManifestReader.Parse(json, _pkgDir, PluginSource.Dev);
        Assert.True(result.IsValid);
        Assert.Single(result.Manifest!.Contributes.Slots);
        Assert.Contains(result.Issues, i => i.Severity == IssueSeverity.Warning && i.Path.Contains("slot", StringComparison.Ordinal));
    }
}
