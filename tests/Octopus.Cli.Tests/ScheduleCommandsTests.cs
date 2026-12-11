using System.Text.Json;
using Octopus.Cli.Commands;
using Octopus.Core.Projects;
using Xunit;

namespace Octopus.Cli.Tests;

public sealed class ScheduleCommandsTests : IDisposable
{
    private readonly string _dataDir = Directory.CreateTempSubdirectory("octopus-cli-sched-data-").FullName;
    private readonly string _projectDir = Directory.CreateTempSubdirectory("octopus-cli-sched-proj-").FullName;

    public void Dispose()
    {
        try { Directory.Delete(_dataDir, recursive: true); } catch (IOException) { }
        try { Directory.Delete(_projectDir, recursive: true); } catch (IOException) { }
    }

    [Fact]
    public async Task Schedule_cli_full_lifecycle_create_list_show_update_pause_resume_run_runs_delete()
    {
        var ct = TestContext.Current.CancellationToken;
        var projectId = await SeedProjectAsync("demo-repo", _projectDir, ct);

        // 1. Create a daily schedule with explicit timezone, model, effort, and misfire policy.
        var (createCode, createOut, createErr) = await RunAsync(
            [
                "create",
                "--project", projectId,
                "--agent", "claude",
                "--title", "Daily health check",
                "--daily", "09:30",
                "--tz", "Asia/Shanghai",
                "--misfire", "runOnce",
                "--model", "claude-sonnet-4-5",
                "--effort", "high",
                "--prompt", "Inspect build status and report failures.",
            ],
            json: true,
            ct);

        Assert.Equal(CliExitCodes.Success, createCode);
        Assert.Equal("", createErr);
        string createdId;
        using (var doc = JsonDocument.Parse(createOut))
        {
            createdId = doc.RootElement.GetProperty("id").GetString()!;
            Assert.False(string.IsNullOrWhiteSpace(createdId));
            Assert.Equal(projectId, doc.RootElement.GetProperty("projectId").GetString());
            Assert.Equal("claude", doc.RootElement.GetProperty("agentId").GetString());
            Assert.Equal("daily", doc.RootElement.GetProperty("kind").GetString());
            Assert.Equal("09:30", doc.RootElement.GetProperty("timeOfDay").GetString());
            Assert.Equal("Asia/Shanghai", doc.RootElement.GetProperty("timeZoneId").GetString());
            Assert.Equal("run_once", doc.RootElement.GetProperty("misfirePolicy").GetString());
            Assert.Equal("claude-sonnet-4-5", doc.RootElement.GetProperty("model").GetString());
            Assert.Equal("high", doc.RootElement.GetProperty("effort").GetString());
            Assert.True(doc.RootElement.GetProperty("enabled").GetBoolean());
            Assert.True(doc.RootElement.TryGetProperty("nextRunAt", out var nextRun) && nextRun.ValueKind == JsonValueKind.String);
        }

        // 2. List schedules in JSON mode.
        var (listCode, listOut, _) = await RunAsync(["list", "--project", projectId], json: true, ct);
        Assert.Equal(CliExitCodes.Success, listCode);
        using (var doc = JsonDocument.Parse(listOut))
        {
            Assert.Equal(1, doc.RootElement.GetArrayLength());
            Assert.Equal(createdId, doc.RootElement[0].GetProperty("id").GetString());
        }

        // 3. Update schedule to weekly with new prompt and clear model.
        var (updateCode, updateOut, updateErr) = await RunAsync(
            [
                "update", createdId,
                "--weekly", "10:15",
                "--days", "mon,wed,fri",
                "--misfire", "skip",
                "--model", "",
                "--prompt", "Run weekly dependency audit.",
            ],
            json: true,
            ct);
        Assert.Equal(CliExitCodes.Success, updateCode);
        Assert.Equal("", updateErr);
        using (var doc = JsonDocument.Parse(updateOut))
        {
            Assert.Equal("weekly", doc.RootElement.GetProperty("kind").GetString());
            Assert.Equal("10:15", doc.RootElement.GetProperty("timeOfDay").GetString());
            Assert.Equal("skip", doc.RootElement.GetProperty("misfirePolicy").GetString());
            Assert.False(doc.RootElement.TryGetProperty("model", out _));
            Assert.Equal("Run weekly dependency audit.", doc.RootElement.GetProperty("prompt").GetString());
        }

        // 4. Pause & resume.
        var (pauseCode, pauseOut, _) = await RunAsync(["pause", createdId], json: true, ct);
        Assert.Equal(CliExitCodes.Success, pauseCode);
        using (var doc = JsonDocument.Parse(pauseOut))
        {
            Assert.False(doc.RootElement.GetProperty("enabled").GetBoolean());
        }

        var (resumeCode, resumeOut, _) = await RunAsync(["resume", createdId], json: true, ct);
        Assert.Equal(CliExitCodes.Success, resumeCode);
        using (var doc = JsonDocument.Parse(resumeOut))
        {
            Assert.True(doc.RootElement.GetProperty("enabled").GetBoolean());
        }

        // 5. Trigger run-now request (persists RunNowRequestedAt for Desktop scheduler pickup).
        var (runCode, _, runErr) = await RunAsync(["run", createdId], json: true, ct);
        Assert.Equal(CliExitCodes.Success, runCode);
        Assert.Equal("", runErr);

        var (runsCode, runsOut, _) = await RunAsync(["runs", createdId], json: true, ct);
        Assert.Equal(CliExitCodes.Success, runsCode);
        using (var doc = JsonDocument.Parse(runsOut))
        {
            Assert.Equal(0, doc.RootElement.GetArrayLength());
        }

        // 6. Show human output.
        var (showCode, showOut, _) = await RunAsync(["show", createdId], json: false, ct);
        Assert.Equal(CliExitCodes.Success, showCode);
        Assert.Contains("Daily health check", showOut, StringComparison.Ordinal);

        // 7. Delete schedule.
        var (delCode, _, delErr) = await RunAsync(["delete", createdId], json: false, ct);
        Assert.Equal(CliExitCodes.Success, delCode);
        Assert.Equal("", delErr);

        var (listAfterCode, listAfterOut, _) = await RunAsync(["list", "--project", projectId], json: true, ct);
        Assert.Equal(CliExitCodes.Success, listAfterCode);
        using (var doc = JsonDocument.Parse(listAfterOut))
        {
            Assert.Equal(0, doc.RootElement.GetArrayLength());
        }
    }

    [Fact]
    public async Task Schedule_cli_supports_once_and_cron_and_rejects_invalid_triggers()
    {
        var ct = TestContext.Current.CancellationToken;
        var projectId = await SeedProjectAsync("cron-repo", _projectDir, ct);

        var (cronCode, cronOut, cronErr) = await RunAsync(
            [
                "create",
                "--project", projectId,
                "--agent", "codex",
                "--cron", "0 9 * * 1-5",
                "--tz", "UTC",
                "--prompt", "Summarize git commits",
            ],
            json: true,
            ct);
        Assert.Equal(CliExitCodes.Success, cronCode);
        Assert.Equal("", cronErr);
        using (var doc = JsonDocument.Parse(cronOut))
        {
            Assert.Equal("cron", doc.RootElement.GetProperty("kind").GetString());
            Assert.Equal("0 9 * * 1-5", doc.RootElement.GetProperty("cron").GetString());
        }

        var (onceCode, onceOut, onceErr) = await RunAsync(
            [
                "create",
                "--project", projectId,
                "--agent", "claude",
                "--once", "2027-01-15 14:30",
                "--tz", "Asia/Shanghai",
                "--prompt", "Release checklist",
            ],
            json: true,
            ct);
        Assert.Equal(CliExitCodes.Success, onceCode);
        Assert.Equal("", onceErr);
        using (var doc = JsonDocument.Parse(onceOut))
        {
            Assert.Equal("once", doc.RootElement.GetProperty("kind").GetString());
        }

        // Invalid timezone fails with usage error.
        var (badTzCode, _, badTzErr) = await RunAsync(
            [
                "create",
                "--project", projectId,
                "--agent", "claude",
                "--daily", "09:00",
                "--tz", "Mars/Olympus",
                "--prompt", "Invalid tz",
            ],
            json: false,
            ct);
        Assert.Equal(CliExitCodes.Usage, badTzCode);
        Assert.Contains("Mars/Olympus", badTzErr, StringComparison.Ordinal);

        // Missing prompt fails with usage error.
        var (noPromptCode, _, _) = await RunAsync(
            ["create", "--project", projectId, "--agent", "claude", "--daily", "09:00"],
            json: false,
            ct);
        Assert.Equal(CliExitCodes.Usage, noPromptCode);
    }

    private async Task<string> SeedProjectAsync(string name, string path, CancellationToken ct)
    {
        var opts = new CliGlobalOptions(Json: false, Quiet: true, DataDirectory: _dataDir, ServerUrl: null, CommandArgs: []);
        await using var ctx = CliContext.Build(opts, TextWriter.Null, TextWriter.Null);
        var doc = await ctx.Projects.LoadAsync(ct);
        var project = new Project
        {
            Id = "proj_test_" + Guid.NewGuid().ToString("N")[..6],
            Name = name,
            Path = path,
        };
        doc.Projects.Add(project);
        await ctx.Projects.SaveAsync(doc, ct);
        return project.Id;
    }

    private async Task<(int Code, string Stdout, string Stderr)> RunAsync(string[] args, bool json, CancellationToken ct)
    {
        var opts = new CliGlobalOptions(Json: json, Quiet: false, DataDirectory: _dataDir, ServerUrl: null, CommandArgs: args);
        using var stdout = new StringWriter();
        using var stderr = new StringWriter();
        await using var ctx = CliContext.Build(opts, stdout, stderr);
        var code = await ScheduleCommands.RunAsync(ctx, args, ct);
        return (code, stdout.ToString(), stderr.ToString());
    }
}
