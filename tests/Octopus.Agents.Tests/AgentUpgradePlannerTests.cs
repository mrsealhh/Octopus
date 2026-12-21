using Octopus.Core.Agents;

namespace Octopus.Agents.Tests;

public sealed class AgentUpgradePlannerTests
{
    private static AgentInstallHint Hint(string kind, string command) => new() { Kind = kind, Command = command };

    [Theory]
    [InlineData("npm i -g @anthropic-ai/claude-code", "npm i -g @anthropic-ai/claude-code@latest")]
    [InlineData("npm install -g @openai/codex@0.100.0", "npm install -g @openai/codex@latest")]
    [InlineData("brew install codex", "brew upgrade codex")]
    [InlineData("brew install --cask some-cli", "brew upgrade --cask some-cli")]
    [InlineData("uv tool install aider-chat", "uv tool upgrade aider-chat")]
    [InlineData("pipx install goose-ai", "pipx upgrade goose-ai")]
    [InlineData("pip install my-agent", "pip install --upgrade my-agent")]
    [InlineData("python -m pip install my-agent", "python -m pip install --upgrade my-agent")]
    [InlineData("winget install OpenAI.Codex", "winget upgrade OpenAI.Codex")]
    [InlineData("curl -fsSL https://claude.ai/install.sh | bash", "curl -fsSL https://claude.ai/install.sh | bash")]
    public void RewriteUpgradeCommand_transforms_package_managers_and_keeps_scripts(string install, string expected)
    {
        var actual = AgentUpgradePlanner.ToUpgradeHint(Hint("auto", install)).Command;

        Assert.Equal(expected, actual);
    }

    [Fact]
    public void BuildUpgradeHints_prefers_package_manager_matching_installed_path()
    {
        var hints = new[]
        {
            Hint("npm", "npm i -g @openai/codex"),
            Hint("brew", "brew install codex"),
        };

        var brewFirst = AgentUpgradePlanner.BuildUpgradeHints(hints, "/opt/homebrew/bin/codex");
        Assert.Equal("brew upgrade codex", brewFirst[0].Command);
        Assert.Equal("npm i -g @openai/codex@latest", brewFirst[1].Command);

        var npmFirst = AgentUpgradePlanner.BuildUpgradeHints(hints, "/Users/me/.nvm/versions/node/v22/bin/codex");
        Assert.Equal("npm i -g @openai/codex@latest", npmFirst[0].Command);
    }

    [Fact]
    public void TryExtractNpmPackage_handles_scoped_and_unscoped_packages()
    {
        Assert.Equal(
            "@anthropic-ai/claude-code",
            AgentUpgradePlanner.TryExtractNpmPackage([Hint("npm", "npm i -g @anthropic-ai/claude-code")]));
        Assert.Equal(
            "opencode-ai",
            AgentUpgradePlanner.TryExtractNpmPackage([Hint("npm", "npm install -g opencode-ai@1.0.0")]));
        Assert.Null(
            AgentUpgradePlanner.TryExtractNpmPackage([Hint("brew", "brew install codex")]));
    }

    [Theory]
    [InlineData("2.1.10 (Claude Code)", "2.1.11", true)]
    [InlineData("v0.170.0", "0.177.4", true)]
    [InlineData("2.1.11", "2.1.11", false)]
    [InlineData("2.2.0", "2.1.99", false)]
    [InlineData(null, "1.0.0", false)]
    [InlineData("1.0.0", null, false)]
    public void IsNewerVersion_compares_semver_safely(string? installed, string? latest, bool expected)
    {
        Assert.Equal(expected, AgentUpgradePlanner.IsNewerVersion(installed, latest));
    }
}
