using System.Text.Json;
using Octopus.Acp.Dialects;
using Octopus.Acp.Protocol;

namespace Octopus.Acp.Tests;

public sealed class AcpSkillProfileTests
{
    [Fact]
    public void Priority_dialects_expose_expected_skill_prefixes_and_local_roots()
    {
        var registry = new AcpDialectRegistry();

        var codex = registry.Resolve("codex-acp").SkillProfile;
        Assert.Equal('$', codex!.SkillPrefix);
        Assert.Equal([".codex/skills", ".agents/skills"], codex.LocalSkillRoots);

        var cursor = registry.Resolve("cursor").SkillProfile;
        Assert.Equal('/', cursor!.SkillPrefix);
        Assert.Equal([".cursor/skills", ".agents/skills", ".claude/skills", ".codex/skills"], cursor.LocalSkillRoots);

        var agy = registry.Resolve("antigravity").SkillProfile;
        Assert.Equal('/', agy!.SkillPrefix);
        Assert.Equal([".agents/skills", ".gemini/skills", ".gemini/config/skills", ".gemini/antigravity/skills"], agy.LocalSkillRoots);

        var devin = registry.Resolve("devin").SkillProfile;
        Assert.Equal('/', devin!.SkillPrefix);
        Assert.Equal([".devin/skills", ".agents/skills"], devin.LocalSkillRoots);
    }

    [Fact]
    public void Non_codex_dialects_do_not_absorb_dollar_prefixed_command_names()
    {
        using var doc = JsonDocument.Parse("""
            [
              { "name": "$compact", "description": "Dollar is literal outside Codex" },
              { "name": "/review", "description": "Slash still trims" }
            ]
            """);

        var commands = AcpProtocolParser.ParseAvailableCommands(doc.RootElement, GenericAcpDialect.Instance);

        Assert.Equal("$compact", commands[0].Name);
        Assert.False(commands[0].IsSkill);
        Assert.Equal("review", commands[1].Name);
    }

    [Fact]
    public void Codex_dollar_commands_parse_as_bare_skill_names_never_slash_dollar_names()
    {
        using var doc = JsonDocument.Parse("""
            [
              { "name": "$review-skill", "description": "Review the change" },
              { "name": "/compact", "description": "Compact the session" }
            ]
            """);

        var commands = AcpProtocolParser.ParseAvailableCommands(doc.RootElement, new CodexAdapterDialect());

        Assert.Equal(2, commands.Count);
        Assert.Equal("review-skill", commands[0].Name);
        Assert.True(commands[0].IsSkill);
        Assert.DoesNotContain("$", commands[0].Name);
        Assert.Equal("compact", commands[1].Name);
        Assert.False(commands[1].IsSkill);
    }

    [Fact]
    public void Codex_v2_session_start_parses_inline_availableCommands_and_withholds_blocked_ones()
    {
        using var doc = JsonDocument.Parse("""
            {
              "sessionId": "sess-v2-1",
              "availableCommands": [
                { "name": "/init", "description": "Generate AGENTS.md" },
                { "name": "compact", "description": "Compact context" },
                { "name": "$deploy-skill", "description": "Deploy skill" },
                { "name": "clear", "description": "Withheld in Codex" }
              ]
            }
            """);

        var started = AcpProtocolParser.ParseSessionStart("new", null, doc.RootElement, new CodexAdapterDialect());

        Assert.NotNull(started.AvailableCommands);
        Assert.Equal(3, started.AvailableCommands!.Count);
        Assert.Equal("init", started.AvailableCommands[0].Name);
        Assert.False(started.AvailableCommands[0].IsSkill);
        Assert.Equal("compact", started.AvailableCommands[1].Name);
        Assert.False(started.AvailableCommands[1].IsSkill);
        Assert.Equal("deploy-skill", started.AvailableCommands[2].Name);
        Assert.True(started.AvailableCommands[2].IsSkill);
    }
}
