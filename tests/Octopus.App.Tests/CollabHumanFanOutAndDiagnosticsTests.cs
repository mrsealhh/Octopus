using System.Diagnostics;
using System.Text.Json.Nodes;
using Avalonia.Headless.XUnit;
using Octopus.Acp.Protocol;
using Octopus.Agents;
using Octopus.App.Activity;
using Octopus.App.Collab;
using Octopus.App.Collab.Ledger;
using Octopus.App.Collab.Snapshots;
using Octopus.App.Collab.Tools;
using Octopus.App.Composition;
using Octopus.App.Dialogs;
using Octopus.App.Explorer.Collab;
using Octopus.App.Services;
using Octopus.App.Services.Workspaces;
using Octopus.Core.Agents;
using Octopus.Core.Projects;
using Octopus.Core.Usage;
using Octopus.Git;
using Octopus.Platform;
using Octopus.Platform.Unix;
using Octopus.Storage;
using Xunit;

namespace Octopus.App.Tests;

/// <summary>
/// Issue #105 P0 tests: Human-initiated fan-out dispatch (serialized worktree creation, snapshot parity,
/// batch/task ledger recording, MCP ownership isolation, budget guard), batch-aware WorktreeConvergenceViewModel
/// enrichment, and lock-safe Collab Runtime Diagnostics with Cancel/Resume/Approvals.
/// </summary>
public sealed class CollabHumanFanOutAndDiagnosticsTests
{
    private sealed class MinimalBridge(string itemId, string agentId, string title, string cwd) : ICollabSessionBridge
    {
        public string ItemId => itemId;
        public string AgentId => agentId;
        public string DisplayTitle => title;
        public string WorkingDirectory => cwd;
        public bool IsBusy => false;
        public bool IsConnected => true;
        public string? CurrentStatusDetail => null;
        public Task<bool> DeliverCollabPromptAsync(string promptText, string? threadId = null, string? taskId = null, CancellationToken cancellationToken = default) =>
            Task.FromResult(true);
        public string ReadRecentSummary(int maxTurns = 5) => "";
    }

    private sealed class TempAppPaths(string root) : IAppPaths, IDisposable
    {
        public string DataDirectory => Path.Combine(root, "data");
        public string CacheDirectory => Path.Combine(root, "cache");
        public void Dispose()
        {
            try { Directory.Delete(root, recursive: true); } catch { }
        }
    }

    private sealed class StubLoginEnvironment : ILoginEnvironment
    {
        public Task<IReadOnlyDictionary<string, string>> GetAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyDictionary<string, string>>(new Dictionary<string, string>
            {
                ["PATH"] = Environment.GetEnvironmentVariable("PATH") ?? "",
            });
    }

    private sealed class TrackingWorkspaceManager(
        IProjectService projects,
        IGitService git,
        string worktreesRoot,
        int artificialDelayMs = 0) : IWorkspaceManager
    {
        private int _inFlight;
        private int _peakConcurrent;
        private int _createCount;

        public int PeakConcurrentCreates => Volatile.Read(ref _peakConcurrent);
        public int CreateCount => Volatile.Read(ref _createCount);
        public List<CreateWorkspaceRequest> Requests { get; } = [];

        public string HomeDirectory => worktreesRoot;
        public string DefaultWorkspacesRootDirectory => worktreesRoot;
        public string WorkspacesRootDirectory => worktreesRoot;
        public string ComputeWorkspacePath(Project project, string branchName) =>
            Path.Combine(worktreesRoot, branchName.Replace('/', '-'));
        public string ProjectWorkspacesDirectory(Project project) => worktreesRoot;
        public Task SyncAsync(Project project, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<ProjectWorkspace?> PromptAndCreateAsync(Project? project = null, CancellationToken cancellationToken = default) =>
            Task.FromResult<ProjectWorkspace?>(null);
        public Task<bool> RemoveWithConfirmAsync(Project project, ProjectWorkspace workspace, CancellationToken cancellationToken = default) =>
            Task.FromResult(false);
        public string? DefaultAgentDisplayName() => "Claude Code";

        public async Task<CreateWorkspaceResult> CreateAsync(
            Project project,
            CreateWorkspaceRequest request,
            CancellationToken cancellationToken = default)
        {
            var current = Interlocked.Increment(ref _inFlight);
            UpdatePeak(current);
            try
            {
                Interlocked.Increment(ref _createCount);
                lock (Requests) Requests.Add(request);
                if (artificialDelayMs > 0)
                {
                    await Task.Delay(artificialDelayMs, cancellationToken).ConfigureAwait(false);
                }

                var targetPath = ComputeWorkspacePath(project, request.BranchName);
                Directory.CreateDirectory(Path.GetDirectoryName(targetPath)!);
                var added = await git.AddWorktreeAsync(
                    project.Path,
                    targetPath,
                    request.BranchName,
                    request.BaseRef,
                    request.CreateBranch,
                    request.IsRemoteBranch,
                    cancellationToken).ConfigureAwait(false);
                if (!added.Succeeded)
                {
                    return new CreateWorkspaceResult(false, Error: added.Error);
                }

                var head = await git.GetHeadHashAsync(targetPath, cancellationToken).ConfigureAwait(false);
                var ws = new ProjectWorkspace
                {
                    Name = request.BranchName,
                    Branch = request.BranchName,
                    BaseRef = request.BaseRef,
                    Path = Path.GetFullPath(targetPath),
                    IsDelegated = request.IsDelegated,
                    InitialHead = head,
                    CreatedAt = DateTimeOffset.UtcNow,
                    LastActivityAt = DateTimeOffset.UtcNow,
                };
                var saved = projects.AddWorkspace(project, ws);
                return new CreateWorkspaceResult(true, saved);
            }
            finally
            {
                Interlocked.Decrement(ref _inFlight);
            }
        }

        public async Task<GitCommandResult> RemoveAsync(Project project, ProjectWorkspace workspace, bool force = false, CancellationToken cancellationToken = default)
        {
            var rm = await git.RemoveWorktreeAsync(project.Path, workspace.Path, force, cancellationToken).ConfigureAwait(false);
            if (rm.Succeeded) projects.RemoveWorkspace(project, workspace.Id);
            return rm;
        }

        public async Task<RemoveWorkspaceResult> RemoveWorkspaceAsync(
            Project project,
            ProjectWorkspace workspace,
            bool force = false,
            bool deleteBranch = false,
            bool forceDeleteBranch = false,
            CancellationToken cancellationToken = default)
        {
            var rm = await git.RemoveWorktreeAsync(project.Path, workspace.Path, force, cancellationToken).ConfigureAwait(false);
            if (!rm.Succeeded) return new RemoveWorkspaceResult(false, false, rm.Error);
            var branchDeleted = false;
            if (deleteBranch)
            {
                var del = await git.DeleteBranchAsync(project.Path, workspace.Branch, forceDeleteBranch, cancellationToken).ConfigureAwait(false);
                branchDeleted = del.Succeeded;
            }
            projects.RemoveWorkspace(project, workspace.Id);
            return new RemoveWorkspaceResult(true, branchDeleted);
        }

        private void UpdatePeak(int value)
        {
            while (true)
            {
                var prior = Volatile.Read(ref _peakConcurrent);
                if (value <= prior) return;
                if (Interlocked.CompareExchange(ref _peakConcurrent, value, prior) == prior) return;
            }
        }
    }

    private sealed class GitRepoFixture : IDisposable
    {
        private readonly string? _gitExe;
        public string Root { get; }
        public string RepoPath { get; }
        public string WorktreesRoot { get; }
        public GitService Git { get; }
        public bool HasGit => _gitExe is not null;

        public GitRepoFixture()
        {
            Root = Directory.CreateTempSubdirectory("octopus-fanout-test-").FullName;
            RepoPath = Path.Combine(Root, "repo");
            WorktreesRoot = Path.Combine(Root, "worktrees");
            Directory.CreateDirectory(RepoPath);
            Directory.CreateDirectory(WorktreesRoot);

            var locator = new UnixExecutableLocator();
            _gitExe = locator.FindAll("git", Environment.GetEnvironmentVariable("PATH")).FirstOrDefault();
            Git = new GitService(new ProcessRunner(), locator, new StubLoginEnvironment());

            if (HasGit)
            {
                RunGit(RepoPath, "init -b main");
                RunGit(RepoPath, "config user.email test@octopus.local");
                RunGit(RepoPath, "config user.name OctopusTest");
                WriteAndCommit(RepoPath, "app.txt", "base-v1\n", "initial commit");
            }
        }

        public void WriteAndCommit(string dir, string relPath, string content, string message)
        {
            var full = Path.Combine(dir, relPath);
            Directory.CreateDirectory(Path.GetDirectoryName(full)!);
            File.WriteAllText(full, content);
            RunGit(dir, $"add \"{relPath}\"");
            RunGit(dir, $"commit -m \"{message}\"");
        }

        public void RunGit(string dir, string args)
        {
            using var proc = Process.Start(new ProcessStartInfo(_gitExe!, args)
            {
                WorkingDirectory = dir,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
            })!;
            proc.WaitForExit();
            if (proc.ExitCode != 0)
            {
                throw new InvalidOperationException($"git {args} failed: {proc.StandardError.ReadToEnd()}");
            }
        }

        public void Dispose()
        {
            try { Directory.Delete(Root, recursive: true); } catch { }
        }
    }

    private sealed class CoordinatorHarness : IDisposable
    {
        public GitRepoFixture Repo { get; }
        public TempAppPaths Paths { get; }
        public IProjectService Projects { get; }
        public Project Project { get; }
        public TrackingWorkspaceManager Workspaces { get; }
        public CollabSourceSnapshotService Snapshots { get; }
        public SessionTelemetryService Telemetry { get; }
        public SessionStatsStore SessionStats { get; }
        public UsageBudgetGuard BudgetGuard { get; }
        public CollabMcpServer Server { get; }
        public CollabCoordinator Coordinator { get; }

        public CoordinatorHarness(int worktreeDelayMs = 0)
        {
            Repo = new GitRepoFixture();
            Paths = new TempAppPaths(Directory.CreateTempSubdirectory("octopus-fanout-store-").FullName);
            Projects = AppHost.Get<IProjectService>();
            Project = Projects.AddProject(Repo.RepoPath);
            Workspaces = new TrackingWorkspaceManager(Projects, Repo.Git, Repo.WorktreesRoot, worktreeDelayMs);
            Snapshots = new CollabSourceSnapshotService(Repo.Git);
            Telemetry = new SessionTelemetryService(Projects);
            SessionStats = new SessionStatsStore(Paths);
            BudgetGuard = new UsageBudgetGuard();
            Server = new CollabMcpServer();

            var store = new CollabStateStore(Paths);
            Coordinator = new CollabCoordinator(
                Projects,
                AppHost.Get<IAgentCatalog>(),
                AppHost.Get<IAgentScanner>(),
                AppHost.Get<ISettingsStore>(),
                Server,
                workspaceManagerFactory: () => Workspaces,
                store: store,
                budgetGuard: BudgetGuard,
                sourceSnapshots: Snapshots,
                git: Repo.Git,
                telemetry: Telemetry);
        }

        public void Dispose()
        {
            Coordinator.Dispose();
            Server.Dispose();
            Telemetry.Dispose();
            SessionStats.Dispose();
            Snapshots.Dispose();
            Repo.Dispose();
            Paths.Dispose();
        }
    }

    [AvaloniaFact]
    public async Task HumanFanOut_SerializesWorktreeCreationPerRepo_RecordsHumanBatchAndTasks_AndRespectsBudgetGuard()
    {
        using var harness = new CoordinatorHarness(worktreeDelayMs: 40);
        if (!harness.Repo.HasGit) return;
        var ct = TestContext.Current.CancellationToken;

        var req1 = new HumanFanOutRequest(
            Prompt: "Implement feature A",
            Seats:
            [
                new HumanFanOutSeat("claude", ModelId: "claude-sonnet-4", Effort: "high"),
                new HumanFanOutSeat("codex", ModelId: "gpt-5", Effort: "medium"),
            ],
            Title: "Batch One");

        var req2 = new HumanFanOutRequest(
            Prompt: "Implement feature B",
            Seats:
            [
                new HumanFanOutSeat("claude"),
                new HumanFanOutSeat("codex"),
            ],
            Title: "Batch Two");

        // Fire two overlapping fan-out dispatches against the same git repository simultaneously.
        var t1 = Task.Run(() => harness.Coordinator.DispatchHumanFanOutAsync(harness.Project, req1, ct), ct);
        var t2 = Task.Run(() => harness.Coordinator.DispatchHumanFanOutAsync(harness.Project, req2, ct), ct);
        var results = await Task.WhenAll(t1, t2);

        Assert.All(results, r => Assert.True(r.Succeeded, r.Error));
        Assert.Equal(4, harness.Workspaces.CreateCount);
        Assert.Equal(1, harness.Workspaces.PeakConcurrentCreates);
        Assert.All(harness.Workspaces.Requests, r => Assert.True(r.IsDelegated));

        var expectedOwner = CollabFanOut.HumanOwnerKey(harness.Project.Id);
        var diag = harness.Coordinator.GetProjectDiagnosticsSnapshot(harness.Project.Id);
        Assert.Equal(2, diag.Batches.Count);
        Assert.Equal(4, diag.Tasks.Count);
        Assert.All(diag.Batches, b =>
        {
            Assert.Equal(expectedOwner, b.CallerItemId);
            Assert.True(b.IsHumanOwned);
            Assert.Equal(CollabBatchJoinPolicy.All, b.JoinPolicy);
            Assert.Equal(CollabBatchWakePolicy.None, b.WakePolicy);
            Assert.Equal(CollabBatchState.Sealed, b.State);
            Assert.Equal(2, b.Evaluation.Expected);
            Assert.Equal(2, b.Members.Count);
        });
        Assert.All(diag.Tasks, t =>
        {
            Assert.Equal(expectedOwner, t.CallerItemId);
            Assert.True(t.IsHumanOwned);
            Assert.Equal(CollabIsolationMode.Worktree, t.Isolation);
            Assert.False(string.IsNullOrWhiteSpace(t.WorkspaceId));
            Assert.False(string.IsNullOrWhiteSpace(t.WorktreeBranch));
        });

        // Verify UsageBudgetGuard blocks human fan-out before creating any worktree when tripped.
        harness.BudgetGuard.UpdateSettings(new UsageBudgetSettings
        {
            Enabled = true,
            DailyLimitUsd = 1.0,
            Action = UsageBudgetActions.PauseAllAgents,
        });
        harness.BudgetGuard.ReportSpend(new UsageSpendSnapshot(
            TodayUsd: 2.5,
            WeekUsd: 2.5,
            MonthUsd: 2.5,
            UpdatedAt: DateTimeOffset.UtcNow));

        var beforeCount = harness.Workspaces.CreateCount;
        var blocked = await harness.Coordinator.DispatchHumanFanOutAsync(harness.Project, req1, ct);
        Assert.False(blocked.Succeeded);
        Assert.Contains("budget", blocked.Error, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(beforeCount, harness.Workspaces.CreateCount);
    }

    [AvaloniaFact]
    public async Task HumanFanOut_IncludeUncommittedChanges_MaterializesIdenticalSnapshotBytesAcrossAllCandidates()
    {
        using var harness = new CoordinatorHarness();
        if (!harness.Repo.HasGit) return;
        var ct = TestContext.Current.CancellationToken;

        // Create staged, unstaged, and unignored untracked files in the main repo before fan-out.
        File.WriteAllText(Path.Combine(harness.Repo.RepoPath, "staged.txt"), "staged-content\n");
        harness.Repo.RunGit(harness.Repo.RepoPath, "add staged.txt");
        File.WriteAllText(Path.Combine(harness.Repo.RepoPath, "app.txt"), "dirty-unstaged-v2\n");
        File.WriteAllText(Path.Combine(harness.Repo.RepoPath, "notes.txt"), "untracked-payload\n");

        var result = await harness.Coordinator.DispatchHumanFanOutAsync(
            harness.Project,
            new HumanFanOutRequest(
                Prompt: "Fix bug using current dirty tree",
                Seats:
                [
                    new HumanFanOutSeat("claude"),
                    new HumanFanOutSeat("codex"),
                    new HumanFanOutSeat("gemini"),
                ],
                IncludeUncommittedChanges: true),
            ct);

        Assert.True(result.Succeeded, result.Error);
        Assert.NotNull(result.SnapshotId);
        Assert.False(string.IsNullOrWhiteSpace(result.SnapshotFingerprint));
        Assert.Equal(3, result.Candidates.Count);
        Assert.All(result.Candidates, c =>
        {
            Assert.True(c.Succeeded, c.Error);
            Assert.NotNull(c.WorktreePath);
            Assert.Equal("staged-content\n", File.ReadAllText(Path.Combine(c.WorktreePath!, "staged.txt")));
            Assert.Equal("dirty-unstaged-v2\n", File.ReadAllText(Path.Combine(c.WorktreePath!, "app.txt")));
            Assert.Equal("untracked-payload\n", File.ReadAllText(Path.Combine(c.WorktreePath!, "notes.txt")));
        });

        // Snapshot is retired cleanly after all candidates have materialized.
        Assert.Null(harness.Snapshots.Find(result.SnapshotId!));
    }

    [AvaloniaFact]
    public async Task HumanFanOut_AgentMcpOwnershipRules_RefuseAgentAccessToHumanBatchAndWorkspaces()
    {
        using var harness = new CoordinatorHarness();
        if (!harness.Repo.HasGit) return;
        var ct = TestContext.Current.CancellationToken;

        var fanOut = await harness.Coordinator.DispatchHumanFanOutAsync(
            harness.Project,
            new HumanFanOutRequest(
                Prompt: "Compare two approaches",
                Seats:
                [
                    new HumanFanOutSeat("claude"),
                    new HumanFanOutSeat("codex"),
                ]),
            ct);
        Assert.True(fanOut.Succeeded, fanOut.Error);

        // Add an unrelated agent session in the SAME project and attempt MCP workspace/batch operations.
        var bystander = new ProjectItem
        {
            Kind = ProjectItemKind.Agent,
            AgentId = "claude",
            Title = "Bystander Agent",
            Surface = AgentSurface.Gui,
        };
        harness.Projects.AddItem(harness.Project, bystander, activate: false);

        var candidate = fanOut.Candidates[0];
        var wsStatus = await harness.Coordinator.GetWorkspaceStatusAsync(
            bystander.Id,
            new CollabWorkspaceTargetRequest(TaskId: candidate.TaskId, SessionId: null, WorkspaceId: null),
            ct);
        Assert.True(wsStatus["isError"]?.GetValue<bool>() == true);
        Assert.Contains("Forbidden", ToolText(wsStatus), StringComparison.OrdinalIgnoreCase);

        var wsRemove = await harness.Coordinator.RemoveWorkspaceAsync(
            bystander.Id,
            new CollabWorkspaceRemoveRequest(TaskId: null, SessionId: null, WorkspaceId: candidate.WorkspaceId),
            ct);
        Assert.True(wsRemove["isError"]?.GetValue<bool>() == true);
        Assert.Contains("Forbidden", ToolText(wsRemove), StringComparison.OrdinalIgnoreCase);

        var batchResume = await harness.Coordinator.BatchResumeAsync(
            bystander.Id,
            fanOut.BatchId!,
            note: "unauthorized",
            ct);
        Assert.True(batchResume["isError"]?.GetValue<bool>() == true);
        Assert.Contains("Unknown batch", ToolText(batchResume), StringComparison.OrdinalIgnoreCase);
    }

    private static string ToolText(JsonObject result) =>
        result["content"]?[0]?["text"]?.GetValue<string>() ?? "";

    private static JsonObject ToolPayload(JsonObject result)
    {
        Assert.NotEqual(true, result["isError"]?.GetValue<bool>());
        return JsonNode.Parse(ToolText(result))!.AsObject();
    }

    [Fact]
    public void FanOutDispatchViewModel_EnforcesSeatBounds_AndBuildsRequest()
    {
        var agents = new[]
        {
            new FanOutAgentOption("claude", "Claude Code"),
            new FanOutAgentOption("codex", "Codex"),
        };
        var accounts = new[] { new FanOutAccountOption("acc-work", "Work Account") };

        var vm = new FanOutDispatchViewModel(
            agents,
            accountsForAgent: id => id == "claude" ? accounts : [],
            initialPrompt: "  ");

        Assert.Equal(2, vm.Seats.Count);
        Assert.False(vm.CanConfirm); // Blank prompt
        Assert.True(vm.CanAddSeat);
        Assert.False(vm.Seats[0].CanRemove);

        vm.Prompt = "Refactor parser";
        vm.BatchTitle = "Parser A/B";
        vm.IncludeUncommittedChanges = true;
        vm.Seats[0].ModelId = "claude-opus-4";
        vm.Seats[0].SelectedEffort = "high";
        vm.Seats[0].SelectedAccountId = "acc-work";
        Assert.True(vm.CanConfirm);

        vm.AddSeat();
        vm.AddSeat();
        Assert.Equal(4, vm.Seats.Count);
        Assert.False(vm.CanAddSeat);
        Assert.True(vm.Seats[0].CanRemove);

        // Cannot exceed 4 seats.
        vm.AddSeat();
        Assert.Equal(4, vm.Seats.Count);

        vm.RemoveSeat(vm.Seats[^1]);
        Assert.Equal(3, vm.Seats.Count);

        var req = vm.BuildRequest();
        Assert.Equal("Refactor parser", req.Prompt);
        Assert.Equal("Parser A/B", req.Title);
        Assert.True(req.IncludeUncommittedChanges);
        Assert.Equal(3, req.Seats.Count);
        Assert.Equal("claude", req.Seats[0].AgentId);
        Assert.Equal("claude-opus-4", req.Seats[0].ModelId);
        Assert.Equal("high", req.Seats[0].Effort);
        Assert.Equal("acc-work", req.Seats[0].AccountId);
    }

    [AvaloniaFact]
    public async Task WorktreeConvergenceViewModel_JoinsBatchTaskSummaryTelemetryAndStats_FiltersBatch_AndPicksWinner()
    {
        using var harness = new CoordinatorHarness();
        if (!harness.Repo.HasGit) return;
        var ct = TestContext.Current.CancellationToken;

        var fanOut = await harness.Coordinator.DispatchHumanFanOutAsync(
            harness.Project,
            new HumanFanOutRequest(
                Prompt: "Optimize query planner",
                Seats:
                [
                    new HumanFanOutSeat("claude", ModelId: "claude-sonnet-4"),
                    new HumanFanOutSeat("codex", ModelId: "gpt-5"),
                ],
                Title: "Query Planner Shootout"),
            ct);
        Assert.True(fanOut.Succeeded, fanOut.Error);

        var c1 = fanOut.Candidates[0];
        var c2 = fanOut.Candidates[1];

        // Commit distinct edits in each candidate worktree so git diff stats are populated.
        harness.Repo.WriteAndCommit(c1.WorktreePath!, "planner.cs", "line1\nline2\nline3\n", "candidate 1 impl");
        harness.Repo.WriteAndCommit(c2.WorktreePath!, "planner.cs", "alt1\n", "candidate 2 impl");

        // Complete candidate 1's turn with an assistant summary (background settlement).
        harness.Coordinator.NotifyTurnCompleted(
            c1.SessionId!,
            "Implemented hash join planner and added unit tests.",
            new CollabTurnRef(ThreadId: c1.ThreadId, TaskId: c1.TaskId));

        var deadline = DateTimeOffset.UtcNow.AddSeconds(5);
        while (DateTimeOffset.UtcNow < deadline)
        {
            var snap = harness.Coordinator.GetProjectDiagnosticsSnapshot(harness.Project.Id);
            if (snap.Tasks.Any(t => t.TaskId == c1.TaskId && t.Status == CollabTaskStatus.Completed))
            {
                break;
            }
            await Task.Delay(25, ct);
        }

        // Record live telemetry for candidate 1 and cumulative SessionStatsStore stats for both.
        harness.Telemetry.RegisterSession(c1.SessionId!, "claude", "Claude Code", "claude-sonnet-4");
        harness.Telemetry.RecordTurnComplete(
            c1.SessionId!,
            "claude",
            "Claude Code",
            "claude-sonnet-4",
            new AcpUsage { InputTokens = 3200, OutputTokens = 800, TotalTokens = 4000 },
            elapsedSeconds: 18.5);
        harness.Telemetry.RecordContextUsage(c1.SessionId!, 4000, 200_000, costAmount: 0.045, costCurrency: "USD");

        harness.SessionStats.Upsert(new SessionStatsRecord
        {
            SessionId = c1.SessionId!,
            ProjectId = harness.Project.Id,
            AgentId = "claude",
            Model = "claude-sonnet-4",
            StartedAt = DateTimeOffset.UtcNow.AddSeconds(-25),
            DurationMs = 24_000,
            TotalTokens = 4000,
            EstimatedCostUsd = 0.045,
            TotalToolCalls = 6,
            TurnCount = 1,
            ExitReason = SessionExitReasons.Completed,
        });
        harness.SessionStats.Upsert(new SessionStatsRecord
        {
            SessionId = c2.SessionId!,
            ProjectId = harness.Project.Id,
            AgentId = "codex",
            Model = "gpt-5",
            StartedAt = DateTimeOffset.UtcNow.AddSeconds(-40),
            DurationMs = 39_000,
            TotalTokens = 9500,
            EstimatedCostUsd = 0.12,
            TotalToolCalls = 11,
            TurnCount = 2,
            ExitReason = SessionExitReasons.Active,
        });

        var convergenceService = new WorkspaceConvergenceService(
            harness.Repo.Git,
            harness.Workspaces,
            AppHost.Get<IItemActivityService>(),
            AppHost.Get<IAgentCatalog>());

        var vm = new WorktreeConvergenceViewModel(
            harness.Project,
            convergenceService,
            harness.Repo.Git,
            collab: harness.Coordinator,
            telemetry: harness.Telemetry,
            sessionStats: harness.SessionStats);

        // Wait for RefreshAsync triggered in constructor (or explicitly refresh).
        await vm.RefreshAsync();

        Assert.Equal(2, vm.Rows.Count);
        Assert.True(vm.HasBatches);
        Assert.Equal(2, vm.BatchFilterOptions.Count); // All + Query Planner Shootout

        var row1 = Assert.Single(vm.Rows, r => r.WorkspaceId == c1.WorkspaceId);
        var row2 = Assert.Single(vm.Rows, r => r.WorkspaceId == c2.WorkspaceId);

        Assert.True(row1.HasCollabTask);
        Assert.True(row1.HasBatch);
        Assert.Equal(fanOut.BatchId, row1.BatchId);
        Assert.Equal("Query Planner Shootout", row1.BatchBadgeText);
        Assert.Equal(CollabTaskStatus.Completed, row1.CandidateMetadata!.TaskStatus);
        Assert.Contains("hash join planner", row1.FullTaskSummary, StringComparison.Ordinal);
        Assert.Equal(4000, row1.CandidateMetadata.TotalTokens);
        Assert.Equal(0.045, row1.CandidateMetadata.CostUsd);
        Assert.Equal(6, row1.CandidateMetadata.ToolCalls);
        Assert.Contains("4k tok", row1.MetricsSummaryText, StringComparison.Ordinal);
        Assert.Contains("$0.045", row1.MetricsSummaryText, StringComparison.Ordinal);
        Assert.Equal(1, row1.Snapshot.ChangedFileCount);
        Assert.Equal(3, row1.Snapshot.AddedLines);

        Assert.Equal(CollabTaskStatus.Running, row2.CandidateMetadata!.TaskStatus);
        Assert.Equal(9500, row2.CandidateMetadata.TotalTokens);
        Assert.Equal(11, row2.CandidateMetadata.ToolCalls);

        // Filter to the batch explicitly and verify one-click PickWinner marks winner Keep and sibling Discard.
        vm.SelectedBatchFilter = fanOut.BatchId;
        Assert.Equal(2, vm.Rows.Count);

        vm.PickWinner(row1);
        Assert.True(row1.IsKeep);
        Assert.True(row2.IsDiscard);

        var built = vm.BuildRequest();
        Assert.Equal([c1.WorkspaceId!], built.KeepWorkspaceIds);
        Assert.Equal([c2.WorkspaceId!], built.DiscardWorkspaceIds);
    }

    [AvaloniaFact]
    public async Task GetProjectDiagnosticsSnapshot_IsLockSafeUnderConcurrency_JoinsTelemetry_AndSupportsCancelResumeAndApprovals()
    {
        using var harness = new CoordinatorHarness();
        if (!harness.Repo.HasGit) return;
        var ct = TestContext.Current.CancellationToken;

        var fanOut = await harness.Coordinator.DispatchHumanFanOutAsync(
            harness.Project,
            new HumanFanOutRequest(
                Prompt: "Audit security",
                Seats:
                [
                    new HumanFanOutSeat("claude"),
                    new HumanFanOutSeat("codex"),
                ],
                Title: "Security Audit"),
            ct);
        Assert.True(fanOut.Succeeded, fanOut.Error);

        var c1 = fanOut.Candidates[0];
        var c2 = fanOut.Candidates[1];

        // Report a bubbled approval for candidate 1 (owned by human:<projectId> via FindBatchOwnerForItem).
        var ownerForC1 = harness.Coordinator.FindBatchOwnerForItem(c1.SessionId!);
        Assert.Equal(CollabFanOut.HumanOwnerKey(harness.Project.Id), ownerForC1);

        var approvalResponse = (bool?)null;
        harness.Coordinator.ReportChildApproval(new CollabBubbledApproval(
            approvalId: "apr-1",
            parentItemId: ownerForC1!,
            childItemId: c1.SessionId!,
            childAgentId: "claude",
            childTitle: "Claude Code #1",
            toolTitle: "shell",
            detail: "rm -rf /tmp/test",
            warningMessage: "Destructive command",
            respond: allow =>
            {
                approvalResponse = allow;
                harness.Coordinator.ClearChildApproval(c1.SessionId!, "apr-1");
            }));

        // Also create a sealed manual batch owned by an agent in the same project so we can test ResumeBatchAsHumanAsync.
        var lead = new ProjectItem
        {
            Kind = ProjectItemKind.Agent,
            AgentId = "claude",
            Title = "Lead",
            Surface = AgentSurface.Gui,
        };
        var worker = new ProjectItem
        {
            Kind = ProjectItemKind.Agent,
            AgentId = "codex",
            Title = "Worker",
            Surface = AgentSurface.Gui,
        };
        harness.Projects.AddItem(harness.Project, lead, activate: false);
        harness.Projects.AddItem(harness.Project, worker, activate: false);
        harness.Coordinator.RegisterGuiSession(new MinimalBridge(lead.Id, "claude", "Lead", harness.Repo.RepoPath));
        harness.Coordinator.RegisterGuiSession(new MinimalBridge(worker.Id, "codex", "Worker", harness.Repo.RepoPath));

        var openRes = await harness.Coordinator.BatchOpenAsync(
            lead.Id,
            new CollabBatchOpenRequest
            {
                Title = "Manual Gate Batch",
                JoinPolicy = "manual",
                WakePolicy = "idle_only",
            },
            ct);
        var openPayload = ToolPayload(openRes);
        var manualBatchId = openPayload["batch_id"]!.GetValue<string>();
        var delegateRes = await harness.Coordinator.DelegateTaskAsync(
            lead.Id,
            new CollabDelegateRequest(worker.Id, "Run verification")
            {
                Title = "Manual Worker Task",
                Isolation = "shared",
                BatchId = manualBatchId,
            },
            ct);
        Assert.NotEqual(true, delegateRes["isError"]?.GetValue<bool>());
        var sealRes = await harness.Coordinator.BatchSealAsync(lead.Id, manualBatchId, expectedCount: null, idempotencyKey: null, ct);
        Assert.NotEqual(true, sealRes["isError"]?.GetValue<bool>());

        // Record live telemetry for candidate 1 and hammer GetProjectDiagnosticsSnapshot concurrently.
        harness.Telemetry.RegisterSession(c1.SessionId!, "claude", "Claude Code", "claude-sonnet-4");
        harness.Telemetry.RecordTurnComplete(
            c1.SessionId!,
            "claude",
            "Claude Code",
            "claude-sonnet-4",
            new AcpUsage { InputTokens = 1000, OutputTokens = 500, TotalTokens = 1500 },
            elapsedSeconds: 4.0);
        harness.Telemetry.RecordContextUsage(c1.SessionId!, 1500, 100_000, 0.02, "USD");

        var concurrentReads = Enumerable.Range(0, 16).Select(_ => Task.Run(() =>
        {
            for (var i = 0; i < 20; i++)
            {
                harness.Telemetry.RecordStreamChunk(c1.SessionId!, "streaming chunk ", isThought: false);
                var snap = harness.Coordinator.GetProjectDiagnosticsSnapshot(harness.Project.Id);
                Assert.Equal(harness.Project.Id, snap.ProjectId);
                Assert.True(snap.Batches.Count >= 2);
                Assert.True(snap.Tasks.Count >= 2);
            }
        }, ct)).ToArray();
        await Task.WhenAll(concurrentReads);

        // Verify CollabDiagnosticsViewModel surfaces batches, approvals, telemetry, and cancel/resume actions.
        using var diagVm = new CollabDiagnosticsViewModel(
            collab: harness.Coordinator,
            projects: harness.Projects);
        diagVm.IsActive = true;
        diagVm.SetProject(harness.Project.Id);
        diagVm.Refresh();

        Assert.Equal(3, diagVm.ActiveTaskCount);
        Assert.Equal(3, diagVm.PendingExpectationCount);
        Assert.Equal(1, diagVm.PendingApprovalCount);
        Assert.Single(diagVm.PendingApprovals);
        Assert.Equal(2, diagVm.Batches.Count);

        var fanOutBatchRow = Assert.Single(diagVm.Batches, b => b.BatchId == fanOut.BatchId);
        Assert.True(fanOutBatchRow.IsHumanOwned);
        Assert.Equal(2, fanOutBatchRow.Members.Count);
        Assert.Contains("1.5k tok", fanOutBatchRow.MetricsText, StringComparison.Ordinal);

        // Approve the bubbled approval from the diagnostics panel.
        diagVm.PendingApprovals[0].AllowOnceCommand.Execute(null);
        Assert.True(approvalResponse);
        diagVm.Refresh();
        Assert.Empty(diagVm.PendingApprovals);

        // Resume the sealed manual batch from the diagnostics panel.
        var manualBatchRow = Assert.Single(diagVm.Batches, b => b.BatchId == manualBatchId);
        Assert.True(manualBatchRow.CanResume);
        var resumed = await diagVm.ResumeBatchAsync(manualBatchId);
        Assert.True(resumed);

        // Cancel a running candidate task from the diagnostics panel.
        var cancelled = await diagVm.CancelTaskAsync(c2.TaskId!);
        Assert.True(cancelled);

        var afterSnap = harness.Coordinator.GetProjectDiagnosticsSnapshot(harness.Project.Id);
        var c2After = Assert.Single(afterSnap.Tasks, t => t.TaskId == c2.TaskId);
        Assert.Equal(CollabTaskStatus.Cancelled, c2After.Status);
        var manualAfter = Assert.Single(afterSnap.Batches, b => b.BatchId == manualBatchId);
        Assert.Equal(CollabBatchState.Settled, manualAfter.State);
    }
}
