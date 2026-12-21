using Octopus.Plugins.Customizations;
using Octopus.Plugins.Skills;
using Xunit;

namespace Octopus.Plugins.Tests;

public sealed class AgentCustomizationServiceTests : IDisposable
{
    private static readonly string[] DefaultSkillLocations =
        [".agents/skills", ".github/skills", ".claude/skills", "~/.agents/skills", "~/.copilot/skills", "~/.claude/skills"];

    private static readonly string[] DefaultAgentFileLocations =
        [".github/agents", ".claude/agents", "~/.copilot/agents", "~/.claude/agents"];

    private readonly string _root = Directory.CreateTempSubdirectory("octopus-customizations-").FullName;
    private readonly string _home;
    private readonly string _project;

    public AgentCustomizationServiceTests()
    {
        _home = Directory.CreateDirectory(Path.Combine(_root, "home")).FullName;
        _project = Directory.CreateDirectory(Path.Combine(_root, "project")).FullName;
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, true); } catch (IOException) { }
    }

    [Fact]
    public void Prompt_RetriesUnwrittenChangesAndDetectsEditsAndOverrides()
    {
        var tracker = new CustomAgentPromptTracker();
        var body = "old";
        string Read(string _) => body;
        var first = tracker.Prepare("a", "A", "user", Read);
        Assert.NotNull(first);
        var retry = tracker.Prepare("a", "A", "user", Read);
        Assert.NotNull(retry);
        retry.ConfirmWritten();
        Assert.Null(tracker.Prepare("A", "A", "user", Read));
        body = "new";
        var edited = tracker.Prepare("a", "A", "user", Read);
        Assert.NotNull(edited);
        Assert.Contains("new", edited.Text);
        edited.ConfirmWritten();
        Assert.NotNull(tracker.Prepare("a", "A", "project", Read));
        Assert.NotNull(tracker.Prepare(null, null, null, Read));
        Assert.NotNull(tracker.Prepare(null, null, null, Read));
        tracker.Reset();
        first.ConfirmWritten();
        Assert.NotNull(tracker.Prepare("a", "A", "user", Read));
    }

    [Fact]
    public void Snapshot_DetachesLocationsAndTargetsFromLaterUpdates()
    {
        var settings = new Octopus.Core.Settings.AgentCustomizationSettings { SyncTargets = ["claude"] };
        var plan = AgentCustomizationService.Snapshot(settings);
        settings.SkillLocations.Clear();
        settings.AgentFileLocations[0].Enabled = false;
        settings.SyncTargets.Clear();
        Assert.Equal(DefaultSkillLocations, plan.Skills);
        Assert.Equal(DefaultAgentFileLocations, plan.Agents);
        Assert.Equal("claude", Assert.Single(plan.Targets));
    }

    [Fact]
    public void Sync_SkipsLinkedFilesAndRecognizesLinkedLocationRoots()
    {
        var service = new AgentCustomizationService(_home);
        var target = Path.Combine(_home, ".claude", "skills");
        var skill = Path.Combine(_home, "dev", "skills", "example");
        WriteSkill(skill, "example");
        WriteSkill(Path.Combine(target, "native"), "native");
        try
        {
            Directory.CreateSymbolicLink(Path.Combine(_home, "alias"), target);
            File.CreateSymbolicLink(Path.Combine(skill, "linked"), Path.Combine(skill, "SKILL.md"));
        }
        catch (Exception e) when (e is UnauthorizedAccessException || (OperatingSystem.IsWindows() && e.HResult == unchecked((int)0x80070522)))
        {
            return;
        }
        var result = service.Sync(["~/alias", "~/dev/skills"], [], ["claude"], TestContext.Current.CancellationToken);
        Assert.DoesNotContain(result.Entries, e => e.Name == "native");
        Assert.True(File.Exists(Path.Combine(target, "example", "SKILL.md")));
        Assert.False(File.Exists(Path.Combine(target, "example", "linked")));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("  ")]
    public void PromptTracker_ReportsInvalidAgentInstructionsAndAllowsRetry(string? badContent)
    {
        var tracker = new CustomAgentPromptTracker();
        var first = tracker.Prepare("a", "A", "a.md", _ => "Instructions A");
        Assert.NotNull(first);
        first.ConfirmWritten();

        Assert.Throws<InvalidDataException>(() => tracker.Prepare("b", "B", "b.md", _ => badContent));
        Assert.NotNull(tracker.Prepare("b", "B", "b.md", _ => "Instructions B"));
    }

    [Theory]
    [InlineData("claude")]
    [InlineData("codex")]
    public void Sync_SharedTargetFolderKeepsCopiesUntilBothTargetsAreDisabled(string targetId)
    {
        var shared = Directory.CreateDirectory(Path.Combine(_home, ".claude", "skills")).FullName;
        Directory.CreateDirectory(Path.Combine(_home, ".codex"));
        if (OperatingSystem.IsWindows())
        {
            // GitHub's Windows runners may not allow symlinks. A junction exercises the same directory alias.
            var link = Path.Combine(_home, ".codex", "skills");
            using var command = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("cmd.exe",
                $"/d /c mklink /J \"{link}\" \"{shared}\"")
            { CreateNoWindow = true });
            Assert.NotNull(command);
            Assert.True(command.WaitForExit(5000));
            Assert.Equal(0, command.ExitCode);
        }
        else
        {
            Directory.CreateSymbolicLink(Path.Combine(_home, ".codex", "skills"), shared);
        }
        WriteSkill(Path.Combine(_home, "source", "alpha"), "alpha");
        var service = new AgentCustomizationService(_home);
        var ct = TestContext.Current.CancellationToken;
        var copy = Path.Combine(shared, "alpha", "SKILL.md");

        var result = service.Sync(["~/source"], [], [targetId], ct);
        Assert.Equal(1, result.CopiedCount);
        Assert.Equal(0, result.RemovedCount);
        Assert.True(File.Exists(copy));

        var cleared = service.Sync(["~/source"], [], [], ct);
        Assert.Equal(1, cleared.RemovedCount);
        Assert.False(File.Exists(copy));
    }

    [Fact]
    public void Sync_RecognizesALocationLinkWhoseTargetPassesThroughAnotherLink()
    {
        // ~/.claude is itself a link, and ~/alias stores a target under it: the link's target has to be resolved through
        // its parents too, or the location is not recognized as the sync target and its skills are copied onto themselves.
        var service = new AgentCustomizationService(_home);
        var realClaude = Path.Combine(_home, "real-claude");
        WriteSkill(Path.Combine(realClaude, "skills", "native"), "native");
        try
        {
            Directory.CreateSymbolicLink(Path.Combine(_home, ".claude"), realClaude);
            Directory.CreateSymbolicLink(Path.Combine(_home, "alias"), Path.Combine(_home, ".claude", "skills"));
        }
        catch (Exception e) when (e is UnauthorizedAccessException || (OperatingSystem.IsWindows() && e.HResult == unchecked((int)0x80070522)))
        {
            return;
        }
        var result = service.Sync(["~/alias"], [], ["claude"], TestContext.Current.CancellationToken);
        Assert.DoesNotContain(result.Entries, e => e.Name == "native");
        Assert.True(File.Exists(Path.Combine(realClaude, "skills", "native", "SKILL.md")));
    }

    [Fact]
    public void PromptRead_RejectsOversizedFileAfterDiscovery()
    {
        var path = Path.Combine(_home, "agent.md");
        WriteFile(path, new string('x', 256 * 1024 + 1));
        Assert.Null(AgentCustomizationService.ReadBounded(path));
    }

    [Fact]
    public void Discover_RejectsProjectLocalSymlinkedAgentFilesAndEscapingFolders()
    {
        var secret = Path.Combine(_home, "secret.md");
        WriteFile(secret, Agent("secret", "Should never be read from a project symlink"));
        var outsideAgents = Path.Combine(_home, "outside-agents");
        WriteFile(Path.Combine(outsideAgents, "escaped.md"), Agent("escaped", "Outside the project"));

        var projectAgents = Directory.CreateDirectory(Path.Combine(_project, ".github", "agents")).FullName;
        WriteFile(Path.Combine(projectAgents, "local.agent.md"), Agent("local", "Trusted local agent"));
        var linkedFile = Path.Combine(projectAgents, "linked.agent.md");
        var linkedDir = Path.Combine(_project, ".claude", "agents");
        Directory.CreateDirectory(Path.Combine(_project, ".claude"));
        try
        {
            File.CreateSymbolicLink(linkedFile, secret);
            Directory.CreateSymbolicLink(linkedDir, outsideAgents);
        }
        catch (Exception e) when (e is UnauthorizedAccessException || (OperatingSystem.IsWindows() && e.HResult == unchecked((int)0x80070522)))
        {
            return;
        }

        var service = new AgentCustomizationService(_home);
        var agents = service.Discover(CustomizationKind.AgentFile, [".github/agents", ".claude/agents"], _project);

        Assert.Equal(["local"], agents.Select(a => a.Name));
        Assert.Null(AgentCustomizationService.ReadBounded(linkedFile, rejectLinks: true));
        Assert.NotNull(AgentCustomizationService.ReadBounded(linkedFile, rejectLinks: false));
    }

    [Fact]
    public void Discover_FindsSkillsAndAgentFiles_ResolvingTildeAndProjectPaths()
    {
        WriteSkill(Path.Combine(_home, ".agents", "skills", "alpha"), "alpha", "from agents");
        WriteSkill(Path.Combine(_home, ".claude", "skills", "alpha"), "alpha", "from claude");
        WriteSkill(Path.Combine(_project, ".github", "skills", "beta"), "beta");
        WriteFile(Path.Combine(_home, ".copilot", "agents", "reviewer.agent.md"), Agent("reviewer", "Reviews code"));
        WriteFile(Path.Combine(_home, ".claude", "agents", "Planner.md"), Agent("planner", "Plans work"));
        WriteFile(Path.Combine(_home, ".claude", "agents", "README.md"), "# not an agent");
        var service = new AgentCustomizationService(_home);

        var withProject = service.Discover(CustomizationKind.Skill, DefaultSkillLocations, _project);
        Assert.Equal(["beta", "alpha"], withProject.Select(s => s.Name));
        Assert.Equal(SkillInstallScope.ProjectLocal, withProject[0].Scope);
        // The first location in the list wins a name clash.
        Assert.Equal("from agents", withProject[1].Description);

        var userOnly = service.Discover(CustomizationKind.Skill, DefaultSkillLocations, projectRoot: null);
        Assert.Equal(["alpha"], userOnly.Select(s => s.Name));

        var agents = service.Discover(CustomizationKind.AgentFile, DefaultAgentFileLocations, projectRoot: null);
        // The file name is the identity; the front matter name is what the picker shows.
        Assert.Equal(["reviewer", "Planner"], agents.Select(a => a.Name));
        Assert.Equal(["reviewer", "planner"], agents.Select(a => a.DisplayName));
        Assert.Equal("Reviews code", agents[0].Description);

        // README.md is not an agent.
        Assert.Equal(1, service.DescribeLocation(CustomizationKind.AgentFile, "~/.claude/agents", projectRoot: null).ItemCount);
        var relative = service.DescribeLocation(CustomizationKind.Skill, ".github/skills", projectRoot: null);
        Assert.Null(relative.ResolvedPath);
        Assert.False(relative.Exists);
        Assert.Equal(1, service.DescribeLocation(CustomizationKind.Skill, ".github/skills", _project).ItemCount);
    }

    [Fact]
    public void Sync_CopiesUserItemsIntoTargets_WithoutOverwritingTheAgentsOwn()
    {
        WriteSkill(Path.Combine(_home, "dev", "skills", "alpha"), "alpha", "shared alpha");
        WriteFile(Path.Combine(_home, "dev", "skills", "alpha", "references", "notes.md"), "asset");
        WriteSkill(Path.Combine(_home, "dev", "skills", "gamma"), "gamma", "shared gamma");
        WriteSkill(Path.Combine(_home, ".codex", "skills", "gamma"), "gamma", "codex's own gamma");
        WriteFile(Path.Combine(_home, "dev", "agents", "reviewer.agent.md"), Agent("reviewer", "Reviews code"));
        WriteSkill(Path.Combine(_project, ".github", "skills", "project-only"), "project-only");
        var service = new AgentCustomizationService(_home);

        var result = service.Sync(["~/dev/skills", ".github/skills"], ["~/dev/agents"], ["claude", "codex"], TestContext.Current.CancellationToken);

        Assert.Equal(0, result.FailedCount);
        Assert.Contains("shared alpha", ReadText(_home, ".claude", "skills", "alpha", "SKILL.md"));
        Assert.Equal("asset", ReadText(_home, ".claude", "skills", "alpha", "references", "notes.md"));
        Assert.Contains("shared alpha", ReadText(_home, ".codex", "skills", "alpha", "SKILL.md"));
        Assert.Contains("shared gamma", ReadText(_home, ".claude", "skills", "gamma", "SKILL.md"));
        Assert.Contains("codex's own gamma", ReadText(_home, ".codex", "skills", "gamma", "SKILL.md"));
        Assert.Contains(result.Entries, e => e is { TargetId: "codex", Name: "gamma", Outcome: CustomizationSyncOutcome.AlreadyPresent });
        // Claude takes agent files as <name>.md; Codex has no agent file folder.
        Assert.Contains("Reviews code", ReadText(_home, ".claude", "agents", "reviewer.md"));
        Assert.False(Directory.Exists(Path.Combine(_home, ".codex", "agents")));
        // Relative (project) locations are never synced into user folders.
        Assert.False(Directory.Exists(Path.Combine(_home, ".claude", "skills", "project-only")));
    }

    [Fact]
    public void Sync_RemovesItsOwnCopies_WhenNoLongerWanted_AndNeverRediscoversThem()
    {
        WriteSkill(Path.Combine(_home, "dev", "skills", "alpha"), "alpha");
        WriteSkill(Path.Combine(_home, ".claude", "skills", "mine"), "mine");
        WriteFile(Path.Combine(_home, "dev", "agents", "reviewer.agent.md"), Agent("reviewer", "d"));
        var service = new AgentCustomizationService(_home);

        service.Sync(["~/dev/skills"], ["~/dev/agents"], ["claude"], TestContext.Current.CancellationToken);
        Assert.True(Directory.Exists(Path.Combine(_home, ".claude", "skills", "alpha")));

        // ~/.claude/skills as a location lists the user's own skill, not the copy Octopus put there.
        var discovered = service.Discover(CustomizationKind.Skill, ["~/.claude/skills"], projectRoot: null);
        Assert.Equal(["mine"], discovered.Select(s => s.Name));

        // Unchecking the agent removes exactly what Octopus wrote.
        var cleared = service.Sync(["~/dev/skills"], ["~/dev/agents"], [], TestContext.Current.CancellationToken);
        Assert.Equal(2, cleared.RemovedCount);
        Assert.False(Directory.Exists(Path.Combine(_home, ".claude", "skills", "alpha")));
        Assert.False(File.Exists(Path.Combine(_home, ".claude", "agents", "reviewer.md")));
        Assert.False(File.Exists(Path.Combine(_home, ".claude", "skills", AgentCustomizationService.ManifestFileName)));
        Assert.True(Directory.Exists(Path.Combine(_home, ".claude", "skills", "mine")));
    }

    [Fact]
    public void Sync_UpdatesCopies_WhenTheSourceChanges_AndRemovesThemWhenTheSourceIsDeleted()
    {
        var source = Path.Combine(_home, "dev", "skills", "alpha");
        WriteSkill(source, "alpha", "v1");
        var service = new AgentCustomizationService(_home);

        service.Sync(["~/dev/skills"], [], ["claude"], TestContext.Current.CancellationToken);
        WriteSkill(source, "alpha", "v2");
        service.Sync(["~/dev/skills"], [], ["claude"], TestContext.Current.CancellationToken);
        Assert.Contains("v2", ReadText(_home, ".claude", "skills", "alpha", "SKILL.md"));

        Directory.Delete(source, recursive: true);
        var result = service.Sync(["~/dev/skills"], [], ["claude"], TestContext.Current.CancellationToken);
        Assert.Equal(1, result.RemovedCount);
        Assert.False(Directory.Exists(Path.Combine(_home, ".claude", "skills", "alpha")));
    }

    [Fact]
    public void Sync_IgnoresManifestEntriesThatPointOutsideTheAgentFolder()
    {
        var outside = Directory.CreateDirectory(Path.Combine(_home, ".claude", "keep-me")).FullName;
        WriteFile(
            Path.Combine(_home, ".claude", "skills", AgentCustomizationService.ManifestFileName),
            """{ "entries": { "../keep-me": "x", "..": "x" } }""");
        var service = new AgentCustomizationService(_home);

        var result = service.Sync([], [], ["claude"], TestContext.Current.CancellationToken);

        Assert.Equal(0, result.RemovedCount);
        Assert.True(Directory.Exists(outside));
    }

    [Fact]
    public void Discover_KeepsAgentsWithNonAsciiNames_AndSyncsThemUnderTheirFileName()
    {
        WriteFile(Path.Combine(_home, "dev", "agents", "architect.agent.md"), Agent(".NET专家&架构师", "架构设计"));
        WriteFile(Path.Combine(_home, "dev", "agents", "后端开发经理.md"), Agent("后端开发经理", "后端"));
        var service = new AgentCustomizationService(_home);

        var agents = service.Discover(CustomizationKind.AgentFile, ["~/dev/agents"], projectRoot: null);
        Assert.Equal([".NET专家&架构师", "后端开发经理"], agents.Select(a => a.DisplayName));

        service.Sync([], ["~/dev/agents"], ["claude", "copilot"], TestContext.Current.CancellationToken);
        Assert.True(File.Exists(Path.Combine(_home, ".claude", "agents", "architect.md")));
        Assert.True(File.Exists(Path.Combine(_home, ".copilot", "agents", "后端开发经理.agent.md")));
    }

    [Fact]
    public void PromptTracker_SendsInstructionsOncePerChange_AndAnEndNoticeWhenCleared()
    {
        var files = new Dictionary<string, string>
        {
            ["a.md"] = Agent("架构师", "d").Replace("You are 架构师.", "Design before coding.", StringComparison.Ordinal),
            ["b.md"] = Agent("reviewer", "d"),
            ["empty.md"] = "---\nname: empty\n---\n",
        };
        var tracker = new CustomAgentPromptTracker();
        string? Read(string path) => files.GetValueOrDefault(path);

        string? Send(string? id, string? name, string? path)
        {
            var pending = tracker.Prepare(id, name, path, Read);
            pending?.ConfirmWritten();
            return pending?.Text;
        }

        Assert.Null(Send(null, null, null));

        var first = Send("a", "架构师", "a.md");
        Assert.NotNull(first);
        Assert.Contains("custom agent \"架构师\"", first);
        Assert.Contains("Design before coding.", first);
        Assert.DoesNotContain("name: 架构师", first);
        Assert.Null(Send("a", "架构师", "a.md"));

        Assert.Contains("custom agent \"reviewer\"", Send("b", "reviewer", "b.md"));

        // A failed read leaves the prior selection applied until a valid prompt is written.
        Assert.Throws<InvalidDataException>(() => Send("empty", "empty", "empty.md"));
        Assert.Throws<InvalidDataException>(() => Send("gone", "gone", "gone.md"));

        var ended = Send(null, null, null);
        Assert.Contains("<custom-agent-ended name=\"reviewer\">", ended);
        Assert.Null(Send(null, null, null));

        // A new session starts with no instructions, so the same agent is sent again.
        Send("a", "架构师", "a.md");
        tracker.Reset();
        Assert.NotNull(Send("a", "架构师", "a.md"));
    }

    [Fact]
    public void CreateAgentFile_WritesAStarterIntoTheFirstResolvableLocation_UnderAFreeName()
    {
        var service = new AgentCustomizationService(_home);

        // No project: ".github/agents" cannot resolve, so the first user location is used, with Copilot's suffix.
        var userFile = service.CreateAgentFile(DefaultAgentFileLocations, projectRoot: null);
        Assert.Equal(Path.Combine(_home, ".copilot", "agents", "new-agent.agent.md"), userFile);

        // In a project the workspace folder wins, and the name avoids the user agent that would shadow it.
        var projectFile = service.CreateAgentFile(DefaultAgentFileLocations, _project);
        Assert.Equal(Path.Combine(_project, ".github", "agents", "new-agent-2.agent.md"), projectFile);
        var created = service.Discover(CustomizationKind.AgentFile, DefaultAgentFileLocations, _project);
        Assert.Equal(["new-agent-2", "new-agent"], created.Select(a => a.Name));

        var claudeFile = service.CreateAgentFile(["~/.claude/agents"], projectRoot: null);
        Assert.Equal(Path.Combine(_home, ".claude", "agents", "new-agent.md"), claudeFile);
        Assert.StartsWith("---\nname: new-agent\n", File.ReadAllText(claudeFile!).ReplaceLineEndings("\n"), StringComparison.Ordinal);

        Assert.Null(service.CreateAgentFile([".claude/agents"], projectRoot: null));
    }

    private static string Agent(string name, string description) =>
        $"---\nname: {name}\ndescription: {description}\n---\n\nYou are {name}.\n";

    private static void WriteSkill(string dir, string name, string description = "d") =>
        WriteFile(Path.Combine(dir, "SKILL.md"), $"---\nname: {name}\ndescription: {description}\n---\n\nBody.\n");

    private static void WriteFile(string path, string content)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path) ?? path);
        File.WriteAllText(path, content);
    }

    private static string ReadText(params string[] parts) => File.ReadAllText(Path.Combine(parts));
}
