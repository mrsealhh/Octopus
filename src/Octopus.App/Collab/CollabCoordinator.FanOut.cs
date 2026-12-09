using Octopus.App.Collab.Ledger;
using Octopus.App.Collab.Snapshots;
using Octopus.App.Services.Workspaces;
using Octopus.Core.Agents;
using Octopus.Core.Projects;

namespace Octopus.App.Collab;

public sealed partial class CollabCoordinator
{
    private sealed record ResolvedFanOutSeat(
        int SeatIndex,
        AgentDefinition Definition,
        string? ModelId,
        string? Effort,
        string? AccountId,
        string Title);

    private sealed record AdmittedFanOutCandidate(
        ResolvedFanOutSeat Seat,
        string TaskId,
        string ThreadId,
        string DeliveryId,
        ProjectWorkspace Workspace,
        ProjectItem Item);

    /// <summary>
    /// Human-initiated fan-out dispatch over the existing Collab/Worktree/Snapshot backend.
    /// Keeps agent-to-agent MCP ownership checks untouched: the batch and its tasks are owned by
    /// <c>human:&lt;projectId&gt;</c>, so no agent session can claim ownership via MCP tools.
    /// </summary>
    public async Task<HumanFanOutResult> DispatchHumanFanOutAsync(
        Project project,
        HumanFanOutRequest request,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(project);
        ArgumentNullException.ThrowIfNull(request);

        var ownerKey = CollabFanOut.HumanOwnerKey(project.Id);

        HumanFanOutResult Fail(string error, IReadOnlyList<HumanFanOutCandidateResult>? candidates = null) =>
            new(false, null, ownerKey, null, null, null, candidates ?? [], error);

        if (!ProjectLocation.IsOnThisComputer(project) || string.IsNullOrWhiteSpace(project.Path) || !Directory.Exists(project.Path))
        {
            return Fail("Fan-out dispatch requires a local project directory on this computer.");
        }

        var trimmedPrompt = request.Prompt?.Trim() ?? "";
        if (trimmedPrompt.Length == 0)
        {
            return Fail("Enter a prompt to dispatch across candidates.");
        }

        if (request.Seats is null || request.Seats.Count < CollabFanOut.MinSeats || request.Seats.Count > CollabFanOut.MaxSeats)
        {
            return Fail($"Fan-out dispatch requires between {CollabFanOut.MinSeats} and {CollabFanOut.MaxSeats} candidate seats.");
        }

        var requestedPermission = ValidateOptionalPermission(request.Permission, out var permissionError);
        if (permissionError is not null)
        {
            return Fail(permissionError);
        }

        var wm = _workspaceManagerFactory?.Invoke();
        if (wm is null)
        {
            return Fail("WorkspaceManager is unavailable; cannot create isolated candidate worktrees.");
        }

        var resolvedSeats = new List<ResolvedFanOutSeat>(request.Seats.Count);
        for (var i = 0; i < request.Seats.Count; i++)
        {
            var seat = request.Seats[i];
            var normalizedId = ResolveAgentAlias(seat.AgentId?.Trim() ?? "") ?? seat.AgentId?.Trim() ?? "";
            var definition = string.IsNullOrWhiteSpace(normalizedId) ? null : _catalog.Find(normalizedId);
            if (definition is null)
            {
                return Fail($"Unknown agent '{seat.AgentId}' at seat #{i + 1}.");
            }
            if (!definition.SupportsAcp)
            {
                return Fail($"Agent '{definition.Name}' does not support GUI (ACP) sessions required for fan-out.");
            }
            if (_budgetGuard is not null)
            {
                var decision = _budgetGuard.CheckLaunch(definition.Id, project.Path, isBackground: true, consumeOneTimeBypass: false);
                if (!decision.Allowed)
                {
                    return Fail($"Usage budget limit reached for {definition.Name}: {decision.BlockedReason}");
                }
            }

            var modelId = string.IsNullOrWhiteSpace(seat.ModelId) ? null : seat.ModelId.Trim();
            var effort = string.IsNullOrWhiteSpace(seat.Effort) ? null : seat.Effort.Trim();
            var accountId = string.IsNullOrWhiteSpace(seat.AccountId) ? null : seat.AccountId.Trim();
            var label = !string.IsNullOrWhiteSpace(seat.Label)
                ? seat.Label.Trim()
                : modelId is not null
                    ? $"{definition.Name} ({modelId}) #{i + 1}"
                    : $"{definition.Name} #{i + 1}";

            resolvedSeats.Add(new ResolvedFanOutSeat(i, definition, modelId, effort, accountId, label));
        }

        var git = GitForOwnershipChecks();
        string? repoRoot = null;
        if (git is not null)
        {
            repoRoot = await git.FindRepositoryRootAsync(project.Path, ct).ConfigureAwait(false);
        }
        var repoGateKey = Path.GetFullPath(repoRoot ?? project.Path);

        CollabSourceSnapshotInfo? snapshotInfo = null;
        string? baseHead = null;
        if (request.IncludeUncommittedChanges)
        {
            if (_sourceSnapshots is null)
            {
                return Fail("Source snapshot service is unavailable; cannot include uncommitted changes.");
            }
            var prepared = await _sourceSnapshots.PrepareAsync(
                ownerKey,
                project.Path,
                project.Path,
                includeUncommitted: true,
                ct).ConfigureAwait(false);
            if (!prepared.Succeeded || prepared.Snapshot is null)
            {
                return Fail(prepared.Error ?? "Could not prepare source snapshot for uncommitted changes.");
            }
            snapshotInfo = prepared.Snapshot;
            baseHead = snapshotInfo.Head;
        }
        else if (git is not null && repoRoot is not null)
        {
            baseHead = await git.GetHeadHashAsync(repoRoot, ct).ConfigureAwait(false);
        }

        var batchTitle = !string.IsNullOrWhiteSpace(request.Title)
            ? request.Title.Trim()
            : BuildFanOutTitle(trimmedPrompt);
        var batchId = _ledger.NextId("batch");
        var batch = new CollabBatchRecord
        {
            BatchId = batchId,
            CallerItemId = ownerKey,
            Title = batchTitle,
            JoinPolicy = CollabBatchJoinPolicy.All,
            WakePolicy = CollabBatchWakePolicy.None,
            State = CollabBatchState.Open,
            ExceptionalRules = CollabBatchKeys.DefaultExceptionalRules(CollabBatchJoinPolicy.All),
        };

        lock (_ledger.Gate)
        {
            _ledger.AddBatch(batch);
        }

        var candidateResults = new List<HumanFanOutCandidateResult>(resolvedSeats.Count);
        var admitted = new List<AdmittedFanOutCandidate>(resolvedSeats.Count);

        try
        {
            // Serialize git worktree add per repository to avoid .git/config and .git/worktrees lock contention.
            foreach (var seat in resolvedSeats)
            {
                ct.ThrowIfCancellationRequested();

                var taskId = _ledger.NextId("task");
                var threadId = _ledger.NextId("t");
                var deliveryId = _ledger.NextId("dlv");
                var branchName = $"collab/fanout-{seat.Definition.Id}-{taskId[^4..]}";

                ProjectWorkspace? createdWorkspace = null;
                try
                {
                    CreateWorkspaceResult wtResult;
                    using (await _worktreeCreationGates.AcquireAsync(repoGateKey, ct).ConfigureAwait(false))
                    {
                        wtResult = await wm.CreateAsync(
                            project,
                            new CreateWorkspaceRequest(
                                CreateBranch: true,
                                BranchName: branchName,
                                BaseRef: baseHead,
                                IsRemoteBranch: false,
                                Task: null,
                                InjectTaskPrompt: false,
                                AfterCreate: WorkspaceAfterCreate.None,
                                IsDelegated: true),
                            ct).ConfigureAwait(false);
                    }

                    if (!wtResult.Succeeded || wtResult.Workspace is not { } ws)
                    {
                        candidateResults.Add(new HumanFanOutCandidateResult(
                            seat.SeatIndex,
                            seat.Definition.Id,
                            seat.ModelId,
                            seat.Effort,
                            seat.AccountId,
                            Succeeded: false,
                            Error: wtResult.Error ?? "Failed to create candidate git worktree."));
                        continue;
                    }

                    createdWorkspace = ws;
                    if (!ws.IsDelegated)
                    {
                        await InvokeOnUiAsync(() =>
                        {
                            if (ws.IsDelegated) return;
                            ws.IsDelegated = true;
                            _projects.UpdateWorkspace(project, ws);
                        }).ConfigureAwait(false);
                    }

                    if (snapshotInfo is not null)
                    {
                        var materialized = await _sourceSnapshots!.MaterializeAsync(snapshotInfo.SnapshotId, ws.Path, ct).ConfigureAwait(false);
                        if (!materialized.Succeeded)
                        {
                            await BestEffortRemoveFanOutWorkspaceAsync(wm, project, ws).ConfigureAwait(false);
                            candidateResults.Add(new HumanFanOutCandidateResult(
                                seat.SeatIndex,
                                seat.Definition.Id,
                                seat.ModelId,
                                seat.Effort,
                                seat.AccountId,
                                Succeeded: false,
                                Error: materialized.Error ?? "Failed to materialize source snapshot in candidate worktree."));
                            continue;
                        }
                    }

                    var item = new ProjectItem
                    {
                        Kind = ProjectItemKind.Agent,
                        AgentId = seat.Definition.Id,
                        Title = seat.Title,
                        Surface = AgentSurface.Gui,
                        WorkspaceId = ws.Id,
                        WorkingDirectory = ws.Path,
                        ParentItemId = null,
                        CollabIsolation = "worktree",
                        Launch = new AgentLaunchOptions
                        {
                            Model = seat.ModelId,
                            Effort = seat.Effort,
                            AccountId = seat.AccountId,
                            Permission = requestedPermission,
                            Surface = AgentSurface.Gui,
                            Prompt = trimmedPrompt,
                            CollabThreadId = threadId,
                            CollabTaskId = taskId,
                            CollabDeliveryId = deliveryId,
                        },
                    };

                    var thread = new CollabThreadRecord
                    {
                        ThreadId = threadId,
                        Title = seat.Title,
                        InitiatorItemId = ownerKey,
                        ParticipantItemIds = [ownerKey, item.Id],
                        Hops = 1,
                        MaxHops = _policy.DefaultMaxHops,
                        Messages =
                        [
                            new CollabMessageRecord
                            {
                                MessageId = _ledger.NextId("msg"),
                                ThreadId = threadId,
                                FromItemId = ownerKey,
                                FromLabel = "User",
                                ToItemId = item.Id,
                                ToLabel = seat.Title,
                                Round = 1,
                                Text = trimmedPrompt,
                            },
                        ],
                    };

                    var taskRecord = new CollabTaskRecord
                    {
                        TaskId = taskId,
                        CallerItemId = ownerKey,
                        TargetItemId = item.Id,
                        TargetAgentId = seat.Definition.Id,
                        Title = seat.Title,
                        Goal = trimmedPrompt,
                        Isolation = CollabIsolationMode.Worktree,
                        WorktreeBranch = ws.Branch,
                        WorktreePath = ws.Path,
                        WorkspaceId = ws.Id,
                        BaseCommit = ws.InitialHead ?? baseHead,
                        ThreadId = threadId,
                        DeliveryId = deliveryId,
                        AccountId = seat.AccountId,
                        SourceSnapshotId = snapshotInfo?.SnapshotId,
                        SourceSnapshotFingerprint = snapshotInfo?.Fingerprint,
                        SourceSnapshotHead = snapshotInfo?.Head,
                        BatchId = batchId,
                        Stage = $"seat-{seat.SeatIndex + 1}",
                        Status = CollabTaskStatus.Running,
                        LatestActivity = $"Starting {seat.Definition.Name} (Gui)",
                    };

                    lock (_ledger.Gate)
                    {
                        _ledger.AddBatchMember(batch, new CollabBatchMember
                        {
                            TaskId = taskId,
                            SessionId = item.Id,
                            ThreadId = threadId,
                            Stage = taskRecord.Stage,
                        });
                        _ledger.Add(thread);
                        _ledger.Add(taskRecord);
                        var initialPending = new PendingExpectation(
                            ownerKey,
                            taskId,
                            threadId,
                            DateTimeOffset.UtcNow,
                            deliveryId: deliveryId)
                        {
                            Accepted = true,
                            AcceptedSeq = _ledger.RecordAcceptedDelivery(item.Id, threadId),
                            AcceptedThreadRevision = _ledger.GetThreadTurnRevision(threadId),
                        };
                        _ledger.EnqueuePending(item.Id, initialPending);
                        _ledger.SetTaskOwnerDelivery(taskId, deliveryId);
                    }

                    admitted.Add(new AdmittedFanOutCandidate(seat, taskId, threadId, deliveryId, ws, item));
                    candidateResults.Add(new HumanFanOutCandidateResult(
                        seat.SeatIndex,
                        seat.Definition.Id,
                        seat.ModelId,
                        seat.Effort,
                        seat.AccountId,
                        Succeeded: true,
                        TaskId: taskId,
                        SessionId: item.Id,
                        ThreadId: threadId,
                        WorkspaceId: ws.Id,
                        WorktreeBranch: ws.Branch,
                        WorktreePath: ws.Path));
                }
                catch (OperationCanceledException)
                {
                    if (createdWorkspace is not null)
                    {
                        await BestEffortRemoveFanOutWorkspaceAsync(wm, project, createdWorkspace).ConfigureAwait(false);
                    }
                    throw;
                }
                catch (Exception ex)
                {
                    if (createdWorkspace is not null)
                    {
                        await BestEffortRemoveFanOutWorkspaceAsync(wm, project, createdWorkspace).ConfigureAwait(false);
                    }
                    candidateResults.Add(new HumanFanOutCandidateResult(
                        seat.SeatIndex,
                        seat.Definition.Id,
                        seat.ModelId,
                        seat.Effort,
                        seat.AccountId,
                        Succeeded: false,
                        Error: ex.Message));
                }
            }
        }
        finally
        {
            if (snapshotInfo is not null)
            {
                _sourceSnapshots?.Retire(snapshotInfo.SnapshotId);
            }
        }

        if (admitted.Count == 0)
        {
            lock (_ledger.Gate)
            {
                _ledger.SetBatchState(batch, CollabBatchState.Cancelled);
            }
            _ledger.Flush();
            var firstError = candidateResults.FirstOrDefault(c => !string.IsNullOrWhiteSpace(c.Error))?.Error
                ?? "No candidate worktrees could be created.";
            return new HumanFanOutResult(
                Succeeded: false,
                BatchId: null,
                OwnerKey: ownerKey,
                SnapshotId: snapshotInfo?.SnapshotId,
                SnapshotHead: snapshotInfo?.Head,
                SnapshotFingerprint: snapshotInfo?.Fingerprint,
                Candidates: candidateResults,
                Error: firstError);
        }

        lock (_ledger.Gate)
        {
            _ledger.SealBatch(batch, expectedMemberCount: admitted.Count);
        }
        _ledger.Flush();

        // Mount and start all N candidate GUI sessions concurrently.
        var launchTasks = admitted.Select(candidate => StartFanOutCandidateSessionAsync(project, candidate)).ToArray();
        await Task.WhenAll(launchTasks).ConfigureAwait(false);

        var changedIds = new HashSet<string>(StringComparer.Ordinal) { ownerKey };
        foreach (var candidate in admitted)
        {
            changedIds.Add(candidate.Item.Id);
        }
        RaiseChangedForItems(CollabChangeKind.Topology, changedIds);

        return new HumanFanOutResult(
            Succeeded: true,
            BatchId: batchId,
            OwnerKey: ownerKey,
            SnapshotId: snapshotInfo?.SnapshotId,
            SnapshotHead: snapshotInfo?.Head,
            SnapshotFingerprint: snapshotInfo?.Fingerprint,
            Candidates: candidateResults);
    }

    private Task StartFanOutCandidateSessionAsync(Project project, AdmittedFanOutCandidate candidate) =>
        InvokeOnUiAsync(() =>
        {
            _projects.AddItem(project, candidate.Item, activate: false);
            var registry = _tabRegistryFactory?.Invoke();
            if (registry is null || registry.TryEnsureAgentGuiStartedHeadless(project, candidate.Item))
            {
                return;
            }
            var control = registry.GetOrCreate(project, candidate.Item);
            if (control is AgentGui.AgentGuiTabView guiView)
            {
                guiView.EnsureStarted();
            }
        });

    private static async Task BestEffortRemoveFanOutWorkspaceAsync(IWorkspaceManager wm, Project project, ProjectWorkspace ws)
    {
        try
        {
            await wm.RemoveWorkspaceAsync(project, ws, force: true, deleteBranch: true, forceDeleteBranch: true, CancellationToken.None)
                .ConfigureAwait(false);
        }
        catch
        {
            // Cleanup of a failed partial worktree is best-effort.
        }
    }

    private static string BuildFanOutTitle(string prompt)
    {
        var singleLine = prompt.Replace('\r', ' ').Replace('\n', ' ').Trim();
        const int maxLen = 48;
        return singleLine.Length <= maxLen ? singleLine : singleLine[..(maxLen - 1)].TrimEnd() + "…";
    }
}
