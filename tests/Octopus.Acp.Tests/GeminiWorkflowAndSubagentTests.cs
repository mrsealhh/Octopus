using System.Text.Json;
using Octopus.Acp.Dialects;
using Octopus.Acp.Process;
using Octopus.Acp.Protocol;

namespace Octopus.Acp.Tests;

public class GeminiWorkflowAndSubagentTests
{
    private static readonly GeminiAcpDialect Dialect = new();

    [Fact]
    public void Gemini_invoke_agent_delegation_is_classified_as_subagent_launch()
    {
        // Exact wire shape emitted by gemini-cli --acp: no `name` and no `rawInput`.
        using var doc = JsonDocument.Parse("""
            {
              "sessionUpdate": "tool_call",
              "toolCallId": "invoke_agent__call_abc123",
              "status": "in_progress",
              "title": "Delegating to agent 'codebase_investigator'",
              "content": [],
              "locations": [],
              "kind": "think"
            }
            """);

        var tc = AcpProtocolParser.ParseToolCallUpdate(doc.RootElement, Dialect);
        Assert.Equal("invoke_agent", tc.Name);
        Assert.True(tc.IsSubagentLaunch);
        Assert.Equal("codebase_investigator", tc.SubagentType);
        Assert.Equal("Delegating to agent 'codebase_investigator'", tc.Description);
        Assert.Equal("in_progress", tc.Status);
    }

    [Fact]
    public void Gemini_running_subagent_and_remote_and_browser_agents_extract_type_and_prompt()
    {
        using var localDoc = JsonDocument.Parse("""
            {
              "toolCallId": "codebase_investigator-1734000000000-1",
              "status": "in_progress",
              "title": "Running subagent 'codebase_investigator' with inputs: { objective: Map ACP tool call flow }",
              "kind": "think"
            }
            """);
        var local = AcpProtocolParser.ParseToolCallUpdate(localDoc.RootElement, Dialect);
        Assert.True(local.IsSubagentLaunch);
        Assert.Equal("codebase_investigator", local.SubagentType);
        Assert.Equal("Map ACP tool call flow", local.SubagentPrompt);
        Assert.Equal("Map ACP tool call flow", local.Description);

        using var remoteDoc = JsonDocument.Parse("""
            {
              "toolCallId": "invoke_agent-1734000000000-2",
              "status": "in_progress",
              "title": "Calling remote agent Security Reviewer",
              "kind": "think"
            }
            """);
        var remote = AcpProtocolParser.ParseToolCallUpdate(remoteDoc.RootElement, Dialect);
        Assert.True(remote.IsSubagentLaunch);
        Assert.Equal("Security Reviewer", remote.SubagentType);

        using var browserDoc = JsonDocument.Parse("""
            {
              "toolCallId": "browser_agent__call_99",
              "status": "in_progress",
              "title": "Running browser agent with inputs: { task: Verify login page }",
              "kind": "think"
            }
            """);
        var browser = AcpProtocolParser.ParseToolCallUpdate(browserDoc.RootElement, Dialect);
        Assert.True(browser.IsSubagentLaunch);
        Assert.Equal("browser_agent", browser.SubagentType);
        Assert.Equal("Verify login page", browser.SubagentPrompt);
    }

    [Fact]
    public void Gemini_tracker_plan_and_todos_tools_are_classified_without_raw_input()
    {
        using var createDoc = JsonDocument.Parse("""
            {
              "toolCallId": "tracker_create_task__call_1",
              "status": "in_progress",
              "title": "Creating task: Wire Gemini tracker reader",
              "kind": "edit"
            }
            """);
        var create = AcpProtocolParser.ParseToolCallUpdate(createDoc.RootElement, Dialect);
        Assert.Equal("tracker_create_task", create.Name);
        Assert.Equal("task_create", create.WorkflowAction);
        var createdTask = Assert.Single(create.WorkflowTasks);
        Assert.Equal("Wire Gemini tracker reader", createdTask.Content);
        Assert.Equal("pending", createdTask.Status);

        using var updateDoc = JsonDocument.Parse("""
            {
              "toolCallId": "tracker_update_task-1734000000000-2",
              "status": "completed",
              "title": "Updating task a1b2c3",
              "kind": "edit"
            }
            """);
        var update = AcpProtocolParser.ParseToolCallUpdate(updateDoc.RootElement, Dialect);
        Assert.Equal("tracker_update_task", update.Name);
        Assert.Equal("task_update", update.WorkflowAction);
        var updatedTask = Assert.Single(update.WorkflowTasks);
        Assert.Equal("a1b2c3", updatedTask.Id);

        using var listDoc = JsonDocument.Parse("""
            {
              "toolCallId": "tracker_list_tasks__call_3",
              "status": "completed",
              "title": "Listing tasks.",
              "kind": "read"
            }
            """);
        var list = AcpProtocolParser.ParseToolCallUpdate(listDoc.RootElement, Dialect);
        Assert.Equal("tracker_sync", list.WorkflowAction);

        using var enterPlanDoc = JsonDocument.Parse("""
            {
              "toolCallId": "enter_plan_mode__call_4",
              "status": "in_progress",
              "title": "Need to design the migration first",
              "kind": "other"
            }
            """);
        var enterPlan = AcpProtocolParser.ParseToolCallUpdate(enterPlanDoc.RootElement, Dialect);
        Assert.Equal("enter_plan", enterPlan.WorkflowAction);

        using var exitPlanDoc = JsonDocument.Parse("""
            {
              "toolCallId": "exit_plan_mode__call_5",
              "status": "pending",
              "title": "Requesting plan approval for: /tmp/gemini/plans/migration.md",
              "kind": "other"
            }
            """);
        var exitPlan = AcpProtocolParser.ParseToolCallUpdate(exitPlanDoc.RootElement, Dialect);
        Assert.Equal("exit_plan", exitPlan.WorkflowAction);
        Assert.Contains(exitPlan.Locations, l => l.Path == "/tmp/gemini/plans/migration.md");

        using var clearTodosDoc = JsonDocument.Parse("""
            {
              "toolCallId": "write_todos__call_6",
              "status": "completed",
              "title": "Cleared todo list",
              "kind": "other"
            }
            """);
        var clearTodos = AcpProtocolParser.ParseToolCallUpdate(clearTodosDoc.RootElement, Dialect);
        Assert.Equal("todo_clear", clearTodos.WorkflowAction);

        using var richTodosDoc = JsonDocument.Parse("""
            {
              "toolCallId": "write_todos__call_7",
              "status": "completed",
              "title": "Set 3 todo(s)",
              "rawInput": {
                "todos": [
                  { "description": "Inspect bundle", "status": "completed" },
                  { "description": "Implement fix", "status": "in_progress" },
                  { "description": "Old step", "status": "cancelled" }
                ]
              }
            }
            """);
        var richTodos = AcpProtocolParser.ParseToolCallUpdate(richTodosDoc.RootElement, Dialect);
        Assert.Equal("todo_write", richTodos.WorkflowAction);
        Assert.Equal(3, richTodos.WorkflowTasks.Count);
        Assert.Equal("Inspect bundle", richTodos.WorkflowTasks[0].Content);
        Assert.Equal("completed", richTodos.WorkflowTasks[0].Status);
        Assert.Equal("in_progress", richTodos.WorkflowTasks[1].Status);
        Assert.Equal("deleted", richTodos.WorkflowTasks[2].Status);
    }

    [Fact]
    public void GeminiTrackerReader_reads_session_tracker_tasks_in_hierarchy_and_plan_markdown()
    {
        var tempRoot = Directory.CreateTempSubdirectory("octopus-gemini-tracker-").FullName;
        try
        {
            var projectRoot = Path.Combine(tempRoot, "my-repo");
            Directory.CreateDirectory(projectRoot);
            var geminiHome = Path.Combine(tempRoot, "home");
            var geminiDir = Path.Combine(geminiHome, ".gemini");
            var sessionId = "ses-gemini-123";
            var trackerDir = Path.Combine(geminiDir, "tmp", "my-repo", sessionId, "tracker");
            var plansDir = Path.Combine(geminiDir, "tmp", "my-repo", sessionId, "plans");
            Directory.CreateDirectory(trackerDir);
            Directory.CreateDirectory(plansDir);

            File.WriteAllText(
                Path.Combine(geminiDir, "projects.json"),
                JsonSerializer.Serialize(new Dictionary<string, Dictionary<string, string>>
                {
                    ["projects"] = new Dictionary<string, string> { [projectRoot] = "my-repo" },
                }));

            File.WriteAllText(
                Path.Combine(trackerDir, "a1b2c3.json"),
                """
                {
                  "id": "a1b2c3",
                  "title": "Implement Gemini workflow support",
                  "description": "Root epic",
                  "type": "epic",
                  "status": "in_progress",
                  "dependencies": []
                }
                """);
            File.WriteAllText(
                Path.Combine(trackerDir, "d4e5f6.json"),
                """
                {
                  "id": "d4e5f6",
                  "title": "Parse invoke_agent calls",
                  "description": "Child task 1",
                  "type": "task",
                  "status": "closed",
                  "parentId": "a1b2c3",
                  "dependencies": []
                }
                """);
            File.WriteAllText(
                Path.Combine(trackerDir, "112233.json"),
                """
                {
                  "id": "112233",
                  "title": "Sync tracker tasks into UI",
                  "description": "Child task 2",
                  "type": "task",
                  "status": "blocked",
                  "parentId": "a1b2c3",
                  "dependencies": ["d4e5f6"]
                }
                """);

            var entries = GeminiTrackerReader.ReadTrackerTasks(projectRoot, sessionId, geminiHome);
            Assert.Equal(3, entries.Count);
            Assert.Equal("a1b2c3", entries[0].Id);
            Assert.Equal("Implement Gemini workflow support", entries[0].Content);
            Assert.Equal("in_progress", entries[0].Status);

            Assert.Equal("112233", entries[1].Id);
            Assert.Equal("  Sync tracker tasks into UI", entries[1].Content);
            Assert.Equal("pending", entries[1].Status);
            Assert.Equal(["d4e5f6"], entries[1].BlockedBy);

            Assert.Equal("d4e5f6", entries[2].Id);
            Assert.Equal("  Parse invoke_agent calls", entries[2].Content);
            Assert.Equal("completed", entries[2].Status);

            var planPath = Path.Combine(plansDir, "migration.md");
            File.WriteAllText(planPath, "# Migration Plan\n\n1. Update dialect\n2. Add tests\n");
            Assert.Equal("# Migration Plan\n\n1. Update dialect\n2. Add tests", GeminiTrackerReader.TryReadPlanMarkdown(planPath));
        }
        finally
        {
            try { Directory.Delete(tempRoot, true); } catch (IOException) { }
        }
    }
}
