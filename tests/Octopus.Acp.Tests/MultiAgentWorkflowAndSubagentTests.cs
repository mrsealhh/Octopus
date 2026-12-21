using System.Text.Json;
using Octopus.Acp.Dialects;
using Octopus.Acp.Protocol;

namespace Octopus.Acp.Tests;

public sealed class MultiAgentWorkflowAndSubagentTests
{
    [Fact]
    public void Cursor_update_todos_and_task_translate_both_requests_and_notifications()
    {
        var dialect = new CursorAcpDialect();

        using var todosDoc = JsonDocument.Parse("""
            {
              "sessionId": "cur-1",
              "todos": [
                { "id": "1", "text": "Inspect parser", "status": "completed" },
                { "id": "2", "text": "Add dialect tests", "status": "in_progress" }
              ]
            }
            """);

        var reqHandled = dialect.TryHandleRequest("cursor/update_todos", todosDoc.RootElement, "req-1");
        Assert.NotNull(reqHandled);
        Assert.NotNull(reqHandled.ImmediateReply);
        Assert.False(reqHandled.ClearPlan);
        Assert.NotNull(reqHandled.PlanEntries);
        Assert.Equal(2, reqHandled.PlanEntries.Count);
        Assert.Equal("Inspect parser", reqHandled.PlanEntries[0].Content);
        Assert.Equal("completed", reqHandled.PlanEntries[0].Status);
        Assert.Equal("in_progress", reqHandled.PlanEntries[1].Status);

        var notifEvent = Assert.IsType<AcpPlanEvent>(dialect.TryTranslateNotification("cursor/update_todos", todosDoc.RootElement));
        Assert.Equal("cur-1", notifEvent.SessionId);
        Assert.Equal(2, notifEvent.Entries.Count);

        using var clearTodosDoc = JsonDocument.Parse("""{ "sessionId": "cur-1", "todos": [] }""");
        var clearReq = dialect.TryHandleRequest("cursor/update_todos", clearTodosDoc.RootElement, "req-2");
        Assert.NotNull(clearReq);
        Assert.True(clearReq.ClearPlan);
        Assert.IsType<AcpPlanRemovedEvent>(dialect.TryTranslateNotification("cursor/update_todos", clearTodosDoc.RootElement));

        using var taskDoc = JsonDocument.Parse("""
            {
              "sessionId": "cur-1",
              "taskId": "subagent-ref-42",
              "status": "running",
              "description": "Searching repository for pattern matches",
              "metadata": { "agentType": "codebase-search" }
            }
            """);

        var taskReq = dialect.TryHandleRequest("cursor/task", taskDoc.RootElement, "req-3");
        Assert.NotNull(taskReq);
        Assert.NotNull(taskReq.ImmediateReply);
        Assert.NotNull(taskReq.ToolCallUpdate);
        Assert.True(taskReq.ToolCallUpdate.IsSubagentLaunch);
        Assert.Equal("subagent-ref-42", taskReq.ToolCallUpdate.ToolCallId);
        Assert.Equal("codebase-search", taskReq.ToolCallUpdate.SubagentType);
        Assert.Equal("in_progress", taskReq.ToolCallUpdate.Status);
        Assert.Equal("Searching repository for pattern matches", taskReq.ToolCallUpdate.Description);

        var taskNotif = Assert.IsType<AcpToolCallEvent>(dialect.TryTranslateNotification("cursor/task", taskDoc.RootElement));
        Assert.True(taskNotif.Update.IsSubagentLaunch);
        Assert.Equal("codebase-search", taskNotif.Update.SubagentType);
    }

    [Fact]
    public void OpenCode_and_Droid_plan_and_spec_mode_tools_are_classified()
    {
        var openCode = new OpenCodeAcpDialect();
        using var enterDoc = JsonDocument.Parse("""{ "toolCallId": "oc-1", "name": "plan_enter", "status": "in_progress" }""");
        var enter = AcpProtocolParser.ParseToolCallUpdate(enterDoc.RootElement, openCode);
        Assert.Equal("enter_plan", enter.WorkflowAction);

        using var exitDoc = JsonDocument.Parse("""
            {
              "toolCallId": "oc-2",
              "name": "plan_exit",
              "status": "in_progress",
              "rawInput": { "plan_file": "/repo/.opencode/plans/refactor.md" }
            }
            """);
        var exit = AcpProtocolParser.ParseToolCallUpdate(exitDoc.RootElement, openCode);
        Assert.Equal("exit_plan", exit.WorkflowAction);
        Assert.Single(exit.Locations);
        Assert.Equal("/repo/.opencode/plans/refactor.md", exit.Locations[0].Path);

        var droid = new DroidAcpDialect();
        using var enterSpecDoc = JsonDocument.Parse("""{ "toolCallId": "dr-1", "name": "EnterSpecMode", "status": "completed" }""");
        Assert.Equal("enter_plan", AcpProtocolParser.ParseToolCallUpdate(enterSpecDoc.RootElement, droid).WorkflowAction);

        using var exitSpecDoc = JsonDocument.Parse("""
            {
              "toolCallId": "dr-2",
              "name": "ExitSpecMode",
              "status": "in_progress",
              "rawInput": { "spec": "# Spec\n1. Update parser" }
            }
            """);
        var exitSpec = AcpProtocolParser.ParseToolCallUpdate(exitSpecDoc.RootElement, droid);
        Assert.Equal("exit_plan", exitSpec.WorkflowAction);
        Assert.Equal("# Spec\n1. Update parser", exitSpec.PlanMarkdown);
    }

    [Fact]
    public void Kimi_SetTodoList_supports_update_clear_and_query_modes()
    {
        var dialect = new KimiAcpDialect();

        using var setDoc = JsonDocument.Parse("""
            {
              "toolCallId": "km-1",
              "name": "SetTodoList",
              "status": "completed",
              "rawInput": {
                "todos": [
                  { "title": "Read protocol", "status": "done" },
                  { "title": "Patch dialect", "status": "in_progress" }
                ]
              }
            }
            """);
        var set = AcpProtocolParser.ParseToolCallUpdate(setDoc.RootElement, dialect);
        Assert.Equal("todo_write", set.WorkflowAction);
        Assert.Equal(2, set.WorkflowTasks.Count);
        Assert.Equal("Read protocol", set.WorkflowTasks[0].Content);
        Assert.Equal("completed", set.WorkflowTasks[0].Status);
        Assert.Equal("in_progress", set.WorkflowTasks[1].Status);

        using var clearDoc = JsonDocument.Parse("""
            { "toolCallId": "km-2", "name": "SetTodoList", "status": "completed", "rawInput": { "todos": [] } }
            """);
        Assert.Equal("todo_clear", AcpProtocolParser.ParseToolCallUpdate(clearDoc.RootElement, dialect).WorkflowAction);

        using var queryDoc = JsonDocument.Parse("""
            { "toolCallId": "km-3", "name": "SetTodoList", "status": "completed", "rawInput": {} }
            """);
        Assert.Null(AcpProtocolParser.ParseToolCallUpdate(queryDoc.RootElement, dialect).WorkflowAction);
    }

    [Fact]
    public void Copilot_update_todo_markdown_and_background_task_and_read_agent_are_classified()
    {
        var dialect = new CopilotAcpDialect();

        using var todoDoc = JsonDocument.Parse("""
            {
              "toolCallId": "cp-1",
              "name": "update_todo",
              "status": "completed",
              "rawInput": {
                "todos": "- [x] Audit dialects\n- [-] Implement parsers\n- [ ] Run unit tests"
              }
            }
            """);
        var todo = AcpProtocolParser.ParseToolCallUpdate(todoDoc.RootElement, dialect);
        Assert.Equal("todo_write", todo.WorkflowAction);
        Assert.Equal(3, todo.WorkflowTasks.Count);
        Assert.Equal("completed", todo.WorkflowTasks[0].Status);
        Assert.Equal("in_progress", todo.WorkflowTasks[1].Status);
        Assert.Equal("pending", todo.WorkflowTasks[2].Status);

        using var bgTaskDoc = JsonDocument.Parse("""
            {
              "toolCallId": "cp-2",
              "name": "task",
              "status": "in_progress",
              "rawInput": {
                "agent_type": "explore",
                "mode": "background",
                "description": "Search auth flows",
                "prompt": "Find all token validators"
              }
            }
            """);
        var bgTask = AcpProtocolParser.ParseToolCallUpdate(bgTaskDoc.RootElement, dialect);
        Assert.True(bgTask.IsSubagentLaunch);
        Assert.True(bgTask.IsBackground);
        Assert.True(bgTask.SubagentRunsAsynchronously);
        Assert.Equal("explore", bgTask.SubagentType);

        using var readAgentDoc = JsonDocument.Parse("""
            {
              "toolCallId": "cp-3",
              "name": "read_agent",
              "status": "in_progress",
              "rawInput": { "agent_id": "agent-99", "wait": true }
            }
            """);
        var readAgent = AcpProtocolParser.ParseToolCallUpdate(readAgentDoc.RootElement, dialect);
        Assert.Equal("subagent_wait", readAgent.WorkflowAction);
        Assert.Contains("agent-99", readAgent.TargetSubagentIds);
    }

    [Fact]
    public void Goose_todo_write_and_subagent_delegation_tools_resolve_via_meta()
    {
        var dialect = new GooseAcpDialect();

        using var todoDoc = JsonDocument.Parse("""
            {
              "toolCallId": "gs-1",
              "title": "Updating checklist",
              "status": "completed",
              "_meta": { "goose": { "toolCall": { "toolName": "todo__write" } } },
              "rawInput": {
                "content": "1. [x] Read code\n2. [~] Edit parser"
              }
            }
            """);
        var todo = AcpProtocolParser.ParseToolCallUpdate(todoDoc.RootElement, dialect);
        Assert.Equal("todo__write", todo.Name);
        Assert.Equal("todo_write", todo.WorkflowAction);
        Assert.Equal(2, todo.WorkflowTasks.Count);
        Assert.Equal("completed", todo.WorkflowTasks[0].Status);
        Assert.Equal("in_progress", todo.WorkflowTasks[1].Status);

        using var delegateDoc = JsonDocument.Parse("""
            {
              "toolCallId": "gs-2",
              "title": "Delegate research",
              "status": "in_progress",
              "_meta": { "goose": { "toolCall": { "toolName": "summon__delegate" } } },
              "rawInput": {
                "source": "code-reviewer",
                "instructions": "Review ACP protocol parser changes"
              }
            }
            """);
        var delegated = AcpProtocolParser.ParseToolCallUpdate(delegateDoc.RootElement, dialect);
        Assert.True(delegated.IsSubagentLaunch);
        Assert.Equal("code-reviewer", delegated.SubagentType);
        Assert.Equal("Review ACP protocol parser changes", delegated.SubagentPrompt);
    }

    [Fact]
    public void Kiro_use_subagent_and_todo_list_boolean_completed_and_commands_are_parsed()
    {
        var dialect = new KiroAcpDialect();

        using var subDoc = JsonDocument.Parse("""
            {
              "toolCallId": "kr-1",
              "name": "use_subagent",
              "status": "in_progress",
              "rawInput": {
                "agent_name": "security-reviewer",
                "task": "Audit auth endpoints"
              }
            }
            """);
        var sub = AcpProtocolParser.ParseToolCallUpdate(subDoc.RootElement, dialect);
        Assert.True(sub.IsSubagentLaunch);
        Assert.Equal("security-reviewer", sub.SubagentType);
        Assert.Equal("Audit auth endpoints", sub.SubagentPrompt);

        using var todoDoc = JsonDocument.Parse("""
            {
              "toolCallId": "kr-2",
              "name": "todo_list",
              "status": "completed",
              "rawInput": {
                "command": "create",
                "tasks": [
                  { "content": "Audit pool", "completed": true },
                  { "content": "Refactor config", "completed": false }
                ]
              }
            }
            """);
        var todo = AcpProtocolParser.ParseToolCallUpdate(todoDoc.RootElement, dialect);
        Assert.Equal("todo_write", todo.WorkflowAction);
        Assert.Equal(2, todo.WorkflowTasks.Count);
        Assert.Equal("completed", todo.WorkflowTasks[0].Status);
        Assert.Equal("pending", todo.WorkflowTasks[1].Status);

        using var loadDoc = JsonDocument.Parse("""
            { "toolCallId": "kr-3", "name": "todo_list", "status": "completed", "rawInput": { "command": "load" } }
            """);
        Assert.Null(AcpProtocolParser.ParseToolCallUpdate(loadDoc.RootElement, dialect).WorkflowAction);
    }

    [Fact]
    public void Cline_update_todo_list_new_task_and_plan_mode_respond_are_classified()
    {
        var dialect = new ClineAcpDialect();

        using var todoDoc = JsonDocument.Parse("""
            {
              "toolCallId": "cl-1",
              "title": "update_todo_list: 2 items",
              "status": "completed",
              "rawInput": { "todos": "- [x] Step A\n- [ ] Step B" }
            }
            """);
        var todo = AcpProtocolParser.ParseToolCallUpdate(todoDoc.RootElement, dialect);
        Assert.Equal("todo_write", todo.WorkflowAction);
        Assert.Equal(2, todo.WorkflowTasks.Count);

        using var newTaskDoc = JsonDocument.Parse("""
            {
              "toolCallId": "cl-2",
              "title": "new_task: architect",
              "status": "in_progress",
              "rawInput": { "mode": "architect", "message": "Design storage layer" }
            }
            """);
        var sub = AcpProtocolParser.ParseToolCallUpdate(newTaskDoc.RootElement, dialect);
        Assert.True(sub.IsSubagentLaunch);
        Assert.Equal("architect", sub.SubagentType);
        Assert.Equal("Design storage layer", sub.SubagentPrompt);

        using var planDoc = JsonDocument.Parse("""
            {
              "toolCallId": "cl-3",
              "title": "plan_mode_respond",
              "status": "completed",
              "rawInput": {
                "response": "## Architecture Plan\n- Split parser",
                "task_progress": "- [x] Investigate\n- [ ] Implement"
              }
            }
            """);
        var plan = AcpProtocolParser.ParseToolCallUpdate(planDoc.RootElement, dialect);
        Assert.Equal("enter_plan", plan.WorkflowAction);
        Assert.Equal("## Architecture Plan\n- Split parser", plan.PlanMarkdown);
        Assert.Equal(2, plan.WorkflowTasks.Count);
    }

    [Fact]
    public void Hermes_delegate_task_batch_and_Omp_phased_todos_and_OpenHands_task_tracker_are_classified()
    {
        var hermes = new HermesAcpDialect();
        using var batchDoc = JsonDocument.Parse("""
            {
              "toolCallId": "hm-1",
              "title": "delegate_task_async: Research & benchmark",
              "status": "in_progress",
              "rawInput": {
                "tasks": [
                  { "goal": "Research ACP dialects", "role": "researcher" },
                  { "goal": "Benchmark parser speed", "role": "benchmarker" }
                ]
              }
            }
            """);
        var batch = AcpProtocolParser.ParseToolCallUpdate(batchDoc.RootElement, hermes);
        Assert.True(batch.IsSubagentLaunch);
        Assert.True(batch.IsBackground);
        Assert.True(batch.SubagentRunsAsynchronously);
        Assert.Equal("researcher", batch.SubagentType);
        Assert.Contains("Research ACP dialects", batch.SubagentPrompt);
        Assert.Contains("Benchmark parser speed", batch.SubagentPrompt);

        var omp = new OmpAcpDialect();
        using var ompTodoDoc = JsonDocument.Parse("""
            {
              "toolCallId": "omp-1",
              "name": "todo",
              "status": "completed",
              "rawInput": {
                "phases": [
                  {
                    "name": "Phase 1",
                    "tasks": [
                      { "content": "Wire parser", "status": "completed" },
                      { "content": "Old approach", "status": "abandoned" }
                    ]
                  }
                ]
              }
            }
            """);
        var ompTodo = AcpProtocolParser.ParseToolCallUpdate(ompTodoDoc.RootElement, omp);
        Assert.Equal("todo_write", ompTodo.WorkflowAction);
        Assert.Equal(2, ompTodo.WorkflowTasks.Count);
        Assert.Equal("completed", ompTodo.WorkflowTasks[0].Status);
        Assert.Equal("deleted", ompTodo.WorkflowTasks[1].Status);

        using var ompSubDoc = JsonDocument.Parse("""
            {
              "toolCallId": "omp-2",
              "name": "task",
              "status": "in_progress",
              "rawInput": { "agent": "reviewer", "prompt": "Review diff" }
            }
            """);
        var ompSub = AcpProtocolParser.ParseToolCallUpdate(ompSubDoc.RootElement, omp);
        Assert.True(ompSub.IsSubagentLaunch);
        Assert.Equal("reviewer", ompSub.SubagentType);

        var generic = GenericAcpDialect.Instance;
        using var ohTrackerDoc = JsonDocument.Parse("""
            {
              "toolCallId": "oh-1",
              "name": "task_tracker",
              "status": "completed",
              "rawInput": {
                "command": "plan",
                "task_list": [
                  { "id": "t1", "title": "Fix bug", "status": "in_progress" },
                  { "id": "t2", "title": "Add test", "status": "todo" }
                ]
              }
            }
            """);
        var ohTracker = AcpProtocolParser.ParseToolCallUpdate(ohTrackerDoc.RootElement, generic);
        Assert.Equal("todo_write", ohTracker.WorkflowAction);
        Assert.Equal(2, ohTracker.WorkflowTasks.Count);
        Assert.Equal("t1", ohTracker.WorkflowTasks[0].Id);
        Assert.Equal("in_progress", ohTracker.WorkflowTasks[0].Status);
        Assert.Equal("pending", ohTracker.WorkflowTasks[1].Status);

        using var ohViewDoc = JsonDocument.Parse("""
            { "toolCallId": "oh-2", "name": "task_tracker", "status": "completed", "rawInput": { "command": "view" } }
            """);
        Assert.Null(AcpProtocolParser.ParseToolCallUpdate(ohViewDoc.RootElement, generic).WorkflowAction);

        using var qwenDoc = JsonDocument.Parse("""
            {
              "toolCallId": "todo_write__qw_1",
              "status": "completed",
              "rawInput": { "todos": [ { "content": "Ship Qwen support", "status": "in_progress" } ] }
            }
            """);
        var qwenTodo = AcpProtocolParser.ParseToolCallUpdate(qwenDoc.RootElement, new QwenCodeAcpDialect());
        Assert.Equal("todo_write", qwenTodo.WorkflowAction);
        Assert.Single(qwenTodo.WorkflowTasks);

        using var genericKindSubDoc = JsonDocument.Parse("""
            {
              "toolCallId": "gen-sub-1",
              "kind": "subagent",
              "title": "Custom Agent Worker",
              "status": "in_progress"
            }
            """);
        var genericKindSub = AcpProtocolParser.ParseToolCallUpdate(genericKindSubDoc.RootElement, generic);
        Assert.True(genericKindSub.IsSubagentLaunch);
    }
}
