using Octopus.Core.Plugins;
using Octopus.Plugins.Manifests;
using Octopus.Plugins.Runtime.Modules;
using Xunit;

namespace Octopus.Plugins.Tests;

public sealed class Wave3PrimitivesManifestTests
{
    [Fact]
    public void EngineVersion_And_HostCapabilities_Expose_Wave3_Primitives()
    {
        Assert.True(PluginApi.CurrentEngineVersion >= new SemanticVersion(2, 7, 0));
        Assert.Contains("commands.builtinCatalog", EnvModule.HostCapabilities);
        Assert.Contains("keybindings.v1", EnvModule.HostCapabilities);
        Assert.Contains("context.v1", EnvModule.HostCapabilities);
        Assert.Contains("textEditor.willSave", EnvModule.HostCapabilities);
        Assert.Contains("agents.promptIntercept", EnvModule.HostCapabilities);
        Assert.Contains("agents.toolMiddleware", EnvModule.HostCapabilities);
        Assert.Contains("plugins.exports", EnvModule.HostCapabilities);
    }

    [Fact]
    public void ManifestReader_Parses_ExtensionDependencies_And_Wave3_AgentPermissions()
    {
        var manifestJson = """
            {
              "schema": 1,
              "id": "acme.wave3",
              "name": "Wave 3 Demo",
              "version": "1.0.0",
              "engines": { "api": 0, "engine": ">=2.7.0" },
              "main": "main.js",
              "extensionDependencies": ["acme.core", "acme.utils", "acme.core"],
              "permissions": {
                "agents": {
                  "promptIntercept": true,
                  "toolMiddleware": true
                }
              }
            }
            """;

        var result = PluginManifestReader.Parse(manifestJson, packageDirectory: null, PluginSource.Dev);
        Assert.True(result.IsValid, string.Join("\n", result.Issues));
        Assert.Empty(result.Issues);

        var m = result.Manifest!;
        Assert.Equal(["acme.core", "acme.utils"], m.ExtensionDependencies);
        Assert.Contains(m.Permissions.Requests, r => r.Key == "agents.promptIntercept" && r.Risk == PermissionRisk.High);
        Assert.Contains(m.Permissions.Requests, r => r.Key == "agents.toolMiddleware" && r.Risk == PermissionRisk.High);
    }

    [Fact]
    public void ManifestReader_Supports_ArrayForm_AgentPermissions_And_GradesRiskCatalog()
    {
        var manifestJson = """
            {
              "schema": 1,
              "id": "acme.guard",
              "name": "Guard",
              "version": "1.0.0",
              "engines": { "api": 0 },
              "main": "main.js",
              "permissions": {
                "agents": ["promptIntercept", "toolMiddleware"]
              }
            }
            """;

        var result = PluginManifestReader.Parse(manifestJson, packageDirectory: null, PluginSource.Dev);
        Assert.True(result.IsValid, string.Join("\n", result.Issues));
        Assert.Contains(result.Manifest!.Permissions.Requests, r => r.Key == "agents.promptIntercept" && r.Risk == PermissionRisk.High);
        Assert.Contains(result.Manifest.Permissions.Requests, r => r.Key == "agents.toolMiddleware" && r.Risk == PermissionRisk.High);

        Assert.Equal(PermissionRisk.High, PermissionRiskCatalog.RiskOfDeclaredCapability("agents.promptIntercept"));
        Assert.Equal(PermissionRisk.High, PermissionRiskCatalog.RiskOfDeclaredCapability("agents.toolMiddleware"));
        Assert.Equal(PermissionRisk.High, PermissionRiskCatalog.RiskOfDeclaredCapability("textEditor.write"));
        Assert.Equal(PermissionRisk.Medium, PermissionRiskCatalog.RiskOfDeclaredCapability("webview"));
        Assert.Equal(PermissionRisk.Medium, PermissionRiskCatalog.RiskOfDeclaredCapability("textEditor.read"));
    }

    [Fact]
    public void ManifestReader_Rejects_SelfDependency_And_InvalidDependencyId()
    {
        var manifestJson = """
            {
              "schema": 1,
              "id": "acme.self",
              "name": "Self Dep",
              "version": "1.0.0",
              "engines": { "api": 0 },
              "main": "main.js",
              "extensionDependencies": ["acme.self", "INVALID_ID"]
            }
            """;

        var result = PluginManifestReader.Parse(manifestJson, packageDirectory: null, PluginSource.Dev);
        Assert.False(result.IsValid);
        Assert.Empty(result.Manifest!.ExtensionDependencies);
        Assert.Equal(2, result.Issues.Count(i => i.Severity == IssueSeverity.Error));
    }
}
