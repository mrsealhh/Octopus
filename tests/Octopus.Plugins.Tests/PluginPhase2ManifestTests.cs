using Octopus.Core.Plugins;
using Octopus.Plugins.Manifests;
using Octopus.Plugins.Runtime.Modules;
using Xunit;

namespace Octopus.Plugins.Tests;

public sealed class PluginPhase2ManifestTests
{
    [Fact]
    public void Composer_actions_and_slash_commands_parse_and_validate()
    {
        var json = Package.Manifest("acme.composer", """
            "main": "main.js",
            "contributes": {
              "composerActions": [
                { "id": "acme.composer.polish", "title": "Polish", "icon": "lucide:sparkles", "tooltip": "Polish prompt", "order": 10 }
              ],
              "slashCommands": [
                { "id": "acme.composer.review", "name": "/review-diff", "title": "Review Diff", "description": "Insert review checklist" }
              ]
            }
            """);
        var result = PluginManifestReader.Parse(json, null, PluginSource.File);
        Assert.True(result.IsValid, string.Join("; ", result.Issues.Select(i => i.Message)));
        Assert.Empty(result.Issues);
        Assert.False(result.Manifest!.Contributes.IsDeclarativeOnly);

        var action = Assert.Single(result.Manifest.Contributes.ComposerActions);
        Assert.Equal("acme.composer.polish", action.Id);
        Assert.Equal(10, action.Order);

        var slash = Assert.Single(result.Manifest.Contributes.SlashCommands);
        Assert.Equal("review-diff", slash.Name);
        Assert.Equal("Insert review checklist", slash.Description);
    }

    [Fact]
    public void Invalid_slash_command_name_produces_manifest_error()
    {
        var json = Package.Manifest("acme.badslash", """
            "main": "main.js",
            "contributes": {
              "slashCommands": [
                { "id": "acme.badslash.bad", "name": "has space!", "title": "Bad" }
              ]
            }
            """);
        var result = PluginManifestReader.Parse(json, null, PluginSource.File);
        Assert.False(result.IsValid);
        Assert.Contains(result.Issues, i => i.Path.Contains("name", StringComparison.Ordinal));
    }

    [Fact]
    public void Timeline_actions_and_cards_parse_and_validate()
    {
        var json = Package.Manifest("acme.timeline", """
            "main": "main.js",
            "activation": ["onTimeline"],
            "contributes": {
              "timelineActions": [
                { "id": "acme.timeline.export", "title": "Export", "icon": "lucide:share", "tooltip": "Export turn", "role": "any", "order": 20 }
              ],
              "timelineCards": [
                { "id": "acme.timeline.sql", "title": "SQL Preview", "icon": "lucide:database", "role": "assistant", "order": 10 }
              ]
            }
            """);
        var result = PluginManifestReader.Parse(json, null, PluginSource.File);
        Assert.True(result.IsValid, string.Join("; ", result.Issues.Select(i => i.Message)));
        Assert.Empty(result.Issues);
        Assert.False(result.Manifest!.Contributes.IsDeclarativeOnly);
        Assert.Contains("onTimeline", result.Manifest.Activation);

        var action = Assert.Single(result.Manifest.Contributes.TimelineActions);
        Assert.Equal("acme.timeline.export", action.Id);
        Assert.Equal(TimelineActionRole.Any, action.Role);
        Assert.Equal(20, action.Order);

        var card = Assert.Single(result.Manifest.Contributes.TimelineCards);
        Assert.Equal("acme.timeline.sql", card.Id);
        Assert.Equal(TimelineActionRole.Assistant, card.Role);
        Assert.Equal(10, card.Order);
    }

    [Fact]
    public void Invalid_timeline_role_produces_manifest_error()
    {
        var json = Package.Manifest("acme.badtimeline", """
            "main": "main.js",
            "contributes": {
              "timelineCards": [
                { "id": "acme.badtimeline.card", "title": "Bad", "role": "system" }
              ]
            }
            """);
        var result = PluginManifestReader.Parse(json, null, PluginSource.File);
        Assert.False(result.IsValid);
        Assert.Contains(result.Issues, i => i.Path.Contains("role", StringComparison.Ordinal));
    }

    [Fact]
    public void Host_capabilities_advertise_phase2_and_phase3_features()
    {
        Assert.Contains("overlays.v1", EnvModule.HostCapabilities);
        Assert.Contains("composer.actions", EnvModule.HostCapabilities);
        Assert.Contains("composer.slashCommands", EnvModule.HostCapabilities);
        Assert.Contains("timeline.actions", EnvModule.HostCapabilities);
        Assert.Contains("timeline.cards", EnvModule.HostCapabilities);
    }
}
