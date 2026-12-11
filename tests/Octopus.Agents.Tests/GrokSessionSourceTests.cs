using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Octopus.Agents.Sessions;
using Octopus.Agents.Signals;
using Octopus.Platform;

namespace Octopus.Agents.Tests;

public sealed class GrokSessionSourceTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "octopus-grok-sessions-" + Guid.NewGuid().ToString("N"));
    private readonly string _projectA;
    private readonly string _projectB;
    private readonly GrokSessionSource _source = new();

    public GrokSessionSourceTests()
    {
        _projectA = Path.Combine(_root, "code", "app");
        _projectB = Path.Combine(_root, "code", "other");
        Directory.CreateDirectory(_projectA);
        Directory.CreateDirectory(_projectB);
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { }
    }

    private string AccountDir => Path.Combine(_root, ".grok");

    private string WriteSession(
        string bucket,
        string sessionId,
        object? summary,
        IEnumerable<string>? updateLines,
        string? dotCwd = null,
        Encoding? encoding = null)
    {
        var groupDir = Path.Combine(AccountDir, "sessions", bucket);
        var sessionDir = Path.Combine(groupDir, sessionId);
        Directory.CreateDirectory(sessionDir);
        if (dotCwd is not null)
        {
            File.WriteAllText(Path.Combine(groupDir, ".cwd"), dotCwd, Encoding.UTF8);
        }
        if (summary is not null)
        {
            File.WriteAllText(Path.Combine(sessionDir, "summary.json"), JsonSerializer.Serialize(summary), Encoding.UTF8);
        }
        if (updateLines is not null)
        {
            File.WriteAllLines(Path.Combine(sessionDir, "updates.jsonl"), updateLines, encoding ?? new UTF8Encoding(false));
        }
        return Path.Combine(sessionDir, "updates.jsonl");
    }

    private static string J(object value) => JsonSerializer.Serialize(value);

    private static object Envelope(string sessionId, long timestamp, string method, object update, long? agentTimestampMs = null) => new
    {
        timestamp,
        method,
        @params = new
        {
            sessionId,
            update,
            _meta = agentTimestampMs is { } ms ? new { agentTimestampMs = ms } : null,
        },
    };

    [Fact]
    public async Task Lists_grok_sessions_with_metadata_streaming_coalescing_and_cache_invalidation()
    {
        var ct = TestContext.Current.CancellationToken;
        var sessionId = "01a154d7-248e-7480-9a17-5b99b1aec1ab";
        var bucket = Uri.EscapeDataString(_projectA);

        WriteSession(
            bucket,
            sessionId,
            new
            {
                info = new { id = sessionId, cwd = _projectA },
                session_summary = "Fix login timeout",
                generated_title = "Fix login timeout",
                created_at = "2026-12-01T10:00:00Z",
                updated_at = "2026-12-01T10:05:00Z",
                current_model_id = "grok-4.7",
                head_branch = "feat/auth",
                session_kind = "build",
            },
            [
                J(Envelope(sessionId, 1796119205, "session/update", new
                {
                    sessionUpdate = "user_message_chunk",
                    content = new { type = "text", text = "Please fix " },
                    _meta = new { modelId = "grok-4.7", promptIndex = 0 },
                })),
                J(Envelope(sessionId, 1796119205, "session/update", new
                {
                    sessionUpdate = "user_message_chunk",
                    content = new { type = "text", text = "the login timeout" },
                    _meta = new { modelId = "grok-4.7", promptIndex = 0 },
                })),
                J(Envelope(sessionId, 1796119210, "session/update", new
                {
                    sessionUpdate = "agent_thought_chunk",
                    content = new { type = "text", text = "Let me check Auth.cs." },
                })),
                J(Envelope(sessionId, 1796119220, "session/update", new
                {
                    sessionUpdate = "agent_message_chunk",
                    content = new { type = "text", text = "Checked Auth.cs. " },
                })),
                J(Envelope(sessionId, 1796119221, "session/update", new
                {
                    sessionUpdate = "agent_message_chunk",
                    content = new { type = "text", text = "Raised the token refresh timeout to 30s." },
                })),
                J(Envelope(sessionId, 1796119222, "_x.ai/session/update", new
                {
                    sessionUpdate = "turn_completed",
                    stop_reason = "end_turn",
                })),
            ]);

        var sessions = await _source.ListAsync(AccountDir, _projectA, ct);
        var session = Assert.Single(sessions);
        Assert.Equal("grok", session.AgentId);
        Assert.Equal(sessionId, session.SessionId);
        Assert.Equal("Fix login timeout", session.Title);
        Assert.Equal("Checked Auth.cs. Raised the token refresh timeout to 30s.", session.Summary);
        Assert.Equal("assistant", session.SummaryRole);
        Assert.Equal(2, session.MessageCount);
        Assert.Equal("grok-4.7", session.Model);
        Assert.Equal("feat/auth", session.GitBranch);
        Assert.Equal(_projectA, session.WorkingDirectory);
        Assert.Equal(DateTimeOffset.Parse("2026-12-01T10:00:00Z"), session.StartedAt);
        Assert.Equal(DateTimeOffset.Parse("2026-12-01T10:05:00Z"), session.UpdatedAt);
        Assert.Equal(1, _source.FullScans);

        // Cache hit without reparsing.
        Assert.Single(await _source.ListAsync(AccountDir, _projectA, ct));
        Assert.Equal(1, _source.FullScans);

        // Updating summary.json alone (e.g. manual /rename) invalidates the cache.
        var summaryPath = Path.Combine(AccountDir, "sessions", bucket, sessionId, "summary.json");
        File.WriteAllText(summaryPath, J(new
        {
            info = new { id = sessionId, cwd = _projectA },
            session_summary = "Manual Renamed Title",
            generated_title = "Fix login timeout",
            title_is_manual = true,
            created_at = "2026-12-01T10:00:00Z",
            updated_at = "2026-12-01T10:06:00Z",
            current_model_id = "grok-4.7",
        }));
        File.SetLastWriteTimeUtc(summaryPath, DateTime.UtcNow.AddSeconds(2));

        var renamed = Assert.Single(await _source.ListAsync(AccountDir, _projectA, ct));
        Assert.Equal("Manual Renamed Title", renamed.Title);
        Assert.Equal(2, _source.FullScans);
    }

    [Fact]
    public async Task Filters_empty_hidden_subagents_and_other_projects_while_keeping_forks_and_dot_cwd_groups()
    {
        var ct = TestContext.Current.CancellationToken;
        var bucketA = Uri.EscapeDataString(_projectA);
        var bucketB = Uri.EscapeDataString(_projectB);

        // Empty session (summary.json only, no updates.jsonl) -> skipped.
        WriteSession(bucketA, "01a10000-0000-7000-8000-000000000001", new
        {
            info = new { id = "01a10000-0000-7000-8000-000000000001", cwd = _projectA },
            num_messages = 0,
        }, updateLines: null);

        // Hidden session -> skipped.
        WriteSession(bucketA, "01a10000-0000-7000-8000-000000000002", new
        {
            info = new { id = "01a10000-0000-7000-8000-000000000002", cwd = _projectA },
            hidden = true,
        },
        [
            J(Envelope("01a10000-0000-7000-8000-000000000002", 1796119200, "session/update", new
            {
                sessionUpdate = "user_message_chunk",
                content = new { type = "text", text = "hidden prompt" },
            })),
        ]);

        // Subagent session -> skipped.
        WriteSession(bucketA, "01a10000-0000-7000-8000-000000000003", new
        {
            info = new { id = "01a10000-0000-7000-8000-000000000003", cwd = _projectA },
            session_kind = "subagent",
            parent_session_id = "01a10000-0000-7000-8000-000000000004",
        },
        [
            J(Envelope("01a10000-0000-7000-8000-000000000003", 1796119200, "session/update", new
            {
                sessionUpdate = "user_message_chunk",
                content = new { type = "text", text = "subagent task" },
            })),
        ]);

        // Forked top-level session with parent_session_id and slug+.cwd bucket -> kept!
        WriteSession("long-slug-a1b2c3d4", "01a10000-0000-7000-8000-000000000004", new
        {
            info = new { id = "01a10000-0000-7000-8000-000000000004", cwd = _projectA },
            session_kind = "build",
            parent_session_id = "01a10000-0000-7000-8000-000000000000",
            session_summary = "",
            last_turn_summary = "Updated config parser",
        },
        [
            J(Envelope("01a10000-0000-7000-8000-000000000004", 1796119300, "session/update", new
            {
                sessionUpdate = "user_message_chunk",
                content = new { type = "text", text = "Fallback prompt title\nsecond line" },
                _meta = new { modelId = "grok-4.6", promptIndex = 0 },
            })),
        ], dotCwd: _projectA);

        // Other project session -> excluded from ListAsync(_projectA), included in ListAllAsync.
        WriteSession(bucketB, "01a10000-0000-7000-8000-000000000005", new
        {
            info = new { id = "01a10000-0000-7000-8000-000000000005", cwd = _projectB },
            generated_title = "Project B Task",
        },
        [
            J(Envelope("01a10000-0000-7000-8000-000000000005", 1796119400, "session/update", new
            {
                sessionUpdate = "user_message_chunk",
                content = new { type = "text", text = "Work in B" },
            })),
        ]);

        var projectSessions = await _source.ListAsync(AccountDir, _projectA, ct);
        var kept = Assert.Single(projectSessions);
        Assert.Equal("01a10000-0000-7000-8000-000000000004", kept.SessionId);
        Assert.Equal("Fallback prompt title", kept.Title);
        Assert.Equal("Updated config parser", kept.Summary);
        Assert.Equal("assistant", kept.SummaryRole);
        Assert.Equal("grok-4.6", kept.Model);

        var allSessions = await _source.ListAllAsync(AccountDir, ct);
        Assert.Equal(2, allSessions.Count);
        Assert.Equal("01a10000-0000-7000-8000-000000000005", allSessions[0].SessionId);
        Assert.Equal(_projectB, allSessions[0].WorkingDirectory);
        Assert.Equal("01a10000-0000-7000-8000-000000000004", allSessions[1].SessionId);
    }

    [Fact]
    public async Task Reads_user_assistant_and_tool_turns_with_tool_call_updates_and_diff_files()
    {
        var ct = TestContext.Current.CancellationToken;
        var sessionId = "01a20000-0000-7000-8000-000000000010";
        var bucket = Uri.EscapeDataString(_projectA);
        var editedFile = Path.Combine(_projectA, "Program.cs");

        var updatesPath = WriteSession(
            bucket,
            sessionId,
            new
            {
                info = new { id = sessionId, cwd = _projectA },
                generated_title = "Edit Program.cs",
            },
            [
                J(Envelope(sessionId, 1796119500, "session/update", new
                {
                    sessionUpdate = "user_message_chunk",
                    content = new { type = "text", text = "Update Program.cs and run tests" },
                    _meta = new { promptIndex = 0 },
                })),
                J(Envelope(sessionId, 1796119501, "session/update", new
                {
                    sessionUpdate = "agent_thought_chunk",
                    content = new { type = "text", text = "Hidden reasoning" },
                })),
                J(Envelope(sessionId, 1796119502, "session/update", new
                {
                    sessionUpdate = "agent_message_chunk",
                    content = new { type = "text", text = "I will edit " },
                })),
                J(Envelope(sessionId, 1796119502, "session/update", new
                {
                    sessionUpdate = "agent_message_chunk",
                    content = new { type = "text", text = "Program.cs now." },
                })),
                J(Envelope(sessionId, 1796119503, "session/update", new
                {
                    sessionUpdate = "tool_call",
                    toolCallId = "call_1",
                    title = "Edit",
                    kind = "edit",
                    toolName = "edit_file",
                    status = "in_progress",
                    rawInput = new { path = editedFile },
                    locations = new[] { new { path = editedFile, line = 10 } },
                })),
                J(Envelope(sessionId, 1796119504, "session/update", new
                {
                    sessionUpdate = "tool_call_update",
                    toolCallId = "call_1",
                    status = "completed",
                    content = new object[]
                    {
                        new { type = "diff", path = editedFile, oldText = "old", newText = "new" },
                    },
                    rawOutput = new { stdout = "Applied edit" },
                })),
                J(Envelope(sessionId, 1796119505, "session/update", new
                {
                    sessionUpdate = "tool_call",
                    toolCallId = "call_2",
                    title = "Bash",
                    kind = "execute",
                    toolName = "bash",
                    status = "in_progress",
                    rawInput = new { command = "dotnet test" },
                })),
                J(Envelope(sessionId, 1796119506, "session/update", new
                {
                    sessionUpdate = "tool_call_update",
                    toolCallId = "call_2",
                    status = "completed",
                    rawOutput = new { stdout = "Passed: 12", stderr = "" },
                })),
                J(Envelope(sessionId, 1796119507, "session/update", new
                {
                    sessionUpdate = "agent_message_chunk",
                    content = new { type = "text", text = "All 12 tests pass." },
                })),
                J(Envelope(sessionId, 1796119508, "_x.ai/session/update", new
                {
                    sessionUpdate = "turn_completed",
                    stop_reason = "end_turn",
                })),
            ]);

        // Skip huge tool_call_update lines during summary scan.
        var hugeToolUpdate = J(Envelope(sessionId, 1796119509, "session/update", new
        {
            sessionUpdate = "tool_call_update",
            toolCallId = "call_huge",
            status = "completed",
            rawOutput = new { stdout = new string('X', 30_000) },
        }));
        Assert.True(GrokSessionSource.IsSkippableScanLine(hugeToolUpdate));

        var session = Assert.Single(await _source.ListAsync(AccountDir, _projectA, ct));
        Assert.Equal(3, session.MessageCount);
        Assert.Equal("All 12 tests pass.", session.Summary);

        Assert.Equal(updatesPath, GrokSessionSource.FindUpdatesFile(AccountDir, sessionId));

        var transcript = await _source.ReadAsync(session, ct);
        Assert.Equal(
            [SessionTurnRole.User, SessionTurnRole.Assistant, SessionTurnRole.Tool, SessionTurnRole.Tool, SessionTurnRole.Assistant],
            transcript.Turns.Select(t => t.Role).ToArray());
        Assert.Equal("Update Program.cs and run tests", transcript.Turns[0].Text);
        Assert.Equal("I will edit Program.cs now.", transcript.Turns[1].Text);
        Assert.Equal("edit_file", transcript.Turns[2].ToolName);
        Assert.Equal(editedFile, transcript.Turns[2].Text);
        Assert.Equal([editedFile], transcript.Turns[2].Files);
        Assert.Equal("Applied edit", transcript.Turns[2].Output);
        Assert.Equal("bash", transcript.Turns[3].ToolName);
        Assert.Equal("dotnet test", transcript.Turns[3].Text);
        Assert.Equal("Passed: 12", transcript.Turns[3].Output);
        Assert.Equal("All 12 tests pass.", transcript.Turns[4].Text);
    }

    [Fact]
    public async Task Registers_with_AgentSessionService_discovers_extra_grok_homes_and_supports_native_migration()
    {
        var ct = TestContext.Current.CancellationToken;
        var extraHome = Path.Combine(_root, "provider-home");
        var sessionId = "01a30000-0000-7000-8000-000000000020";
        var bucket = Uri.EscapeDataString(_projectA);
        var sessionDir = Path.Combine(extraHome, "sessions", bucket, sessionId);
        Directory.CreateDirectory(sessionDir);
        File.WriteAllText(Path.Combine(sessionDir, "summary.json"), J(new
        {
            info = new { id = sessionId, cwd = _projectA },
            generated_title = "Provider home session",
        }), new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));
        File.WriteAllLines(Path.Combine(sessionDir, "updates.jsonl"),
        [
            J(Envelope(sessionId, 1796119600, "session/update", new
            {
                sessionUpdate = "user_message_chunk",
                content = new { type = "text", text = "Check provider routing" },
            })),
            J(Envelope(sessionId, 1796119610, "session/update", new
            {
                sessionUpdate = "agent_message_chunk",
                content = new { type = "text", text = "Routing verified." },
            })),
        ], new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));

        var services = new ServiceCollection();
        services.AddSingleton<IAppPaths>(new TestPaths(_root));
        services.AddSingleton<IExecutableLocator>(new FakeLocator([]));
        services.AddSingleton<IProcessRunner>(new FakeRunner((_, _, _) => new ProcessResult(1, "", "", false)));
        services.AddSingleton<ILoginEnvironment>(new FakeLoginEnvironment());
        services.AddSingleton<IShellCommandBuilder>(new TestShellBuilder());
        services.AddOctopusAgents();
        using var provider = services.BuildServiceProvider();

        var sessionService = provider.GetRequiredService<IAgentSessionService>();
        Assert.True(sessionService.CanRead("grok"));

        var grokDef = Builtins.Get("grok");
        var kinds = sessionService.MigrationKinds("grok", grokDef);
        Assert.Contains(SessionMigrationKind.Handoff, kinds);
        Assert.NotNull(grokDef.Capabilities.Resume?.ById);

        var directService = new AgentSessionService(
            new EmptyAccountDiscovery(),
            [new GrokSessionSource()],
            [new HandoffSessionConverter()],
            home: _root);
        var indexed = await directService.ListLocalIndexAsync(
            grokDef,
            projectPaths: [_projectA],
            extraAccountDirectories: [extraHome],
            cancellationToken: ct);
        var match = Assert.Single(indexed);
        Assert.Equal(sessionId, match.SessionId);
        Assert.Equal("Provider home session", match.Title);
        Assert.Equal("Routing verified.", match.Summary);

        // Windows path normalization checks.
        Assert.True(GrokSessionSource.SamePath("C:/Users/Dev/app/", @"c:\Users\Dev\app", isWindowsOverride: true));
        Assert.True(GrokSessionSource.SamePath("C:/", @"C:\", isWindowsOverride: true));
        Assert.Equal(@"C:\", GrokSessionSource.NormalizePath("C:/", isWindowsOverride: true));
    }

    private sealed class EmptyAccountDiscovery : IAgentAccountDiscovery
    {
        public Task<IReadOnlyList<AgentAccount>> DiscoverAsync(string agentId, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<AgentAccount>>([]);
    }
}
