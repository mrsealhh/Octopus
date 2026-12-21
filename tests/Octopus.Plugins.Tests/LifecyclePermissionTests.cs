using Octopus.Core.Plugins;
using Octopus.Plugins.Manifests;
using Octopus.Plugins.Runtime;
using Xunit;

namespace Octopus.Plugins.Tests;

public sealed class LifecyclePermissionTests
{
    private static PluginManifest ParseValid(string extra)
    {
        var result = PluginManifestReader.Parse(Package.Manifest(extra: extra), null, PluginSource.File);
        Assert.True(result.IsValid, string.Join("\n", result.Issues));
        return result.Manifest!;
    }

    [Fact]
    public void PermissionReader_parses_sessions_lifecycle_array_string_and_optional_object_forms()
    {
        var arrayManifest = ParseValid("""
            "permissions": {
              "agents": { "sessions": ["lifecycle"] }
            }
            """);
        var arrayReq = Assert.Single(arrayManifest.Permissions.Requests);
        Assert.Equal("agents.sessions.lifecycle", arrayReq.Key);
        Assert.Equal(PermissionRisk.Low, arrayReq.Risk);
        Assert.False(arrayReq.Optional);

        var stringManifest = ParseValid("""
            "permissions": {
              "agents": { "sessions": "lifecycle" }
            }
            """);
        var stringReq = Assert.Single(stringManifest.Permissions.Requests);
        Assert.Equal("agents.sessions.lifecycle", stringReq.Key);
        Assert.Equal(PermissionRisk.Low, stringReq.Risk);
        Assert.False(stringReq.Optional);

        var optionalManifest = ParseValid("""
            "permissions": {
              "agents": { "sessions": { "lifecycle": true, "optional": true } }
            }
            """);
        var optionalReq = Assert.Single(optionalManifest.Permissions.Requests);
        Assert.Equal("agents.sessions.lifecycle", optionalReq.Key);
        Assert.Equal(PermissionRisk.Low, optionalReq.Risk);
        Assert.True(optionalReq.Optional);
    }

    [Fact]
    public void Risk_catalog_grades_agents_sessions_lifecycle_as_low()
    {
        Assert.Equal(PermissionRisk.Low, PermissionRiskCatalog.RiskOfDeclaredCapability("agents.sessions.lifecycle"));
        Assert.Equal(PermissionRisk.Low, PermissionRiskCatalog.EffectiveRisk("low", ["agents.sessions.lifecycle"]));
        Assert.Equal(PermissionRisk.Medium, PermissionRiskCatalog.RiskOfDeclaredCapability("agents.sessions.read"));
        Assert.Equal(PermissionRisk.High, PermissionRiskCatalog.RiskOfDeclaredCapability("agents.sessions.control"));
    }

    [Fact]
    public void Granting_agents_sessions_lifecycle_does_not_grant_read_draft_or_control()
    {
        var manifest = ParseValid("""
            "permissions": {
              "agents": { "sessions": ["lifecycle"] }
            }
            """);
        var record = new PluginRecord
        {
            Enabled = true,
            Source = PluginSource.File,
            Version = manifest.Version,
            Grants = new Dictionary<string, string>
            {
                ["agents.sessions.lifecycle"] = "granted",
            },
        };

        var grants = new PluginGrants(manifest, record, builtin: false);

        Assert.True(grants.Has("agents.sessions.lifecycle"));
        grants.Require("agents.sessions.lifecycle");

        Assert.False(grants.Has("agents.sessions.read"));
        Assert.False(grants.Has("agents.sessions.draft"));
        Assert.False(grants.Has("agents.sessions.control"));
        Assert.Throws<PluginApiException>(() => grants.Require("agents.sessions.read"));
        Assert.Throws<PluginApiException>(() => grants.Require("agents.sessions.draft"));
        Assert.Throws<PluginApiException>(() => grants.Require("agents.sessions.control"));
    }
}
