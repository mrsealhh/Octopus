using System.Collections.Concurrent;
using System.Text;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Octopus.Acp;
using Octopus.Acp.Client;
using Octopus.Acp.Dialects;
using Octopus.Acp.Process;
using Octopus.Acp.Protocol;
using Octopus.Acp.Transport;
using Octopus.Agents;
using Octopus.Agents.Providers;
using Octopus.App.Collab;
using Octopus.Cli.Runtime;
using Octopus.Core.Agents;
using Octopus.Core.Projects;
using Octopus.FileSystem;
using Octopus.Git;
using Octopus.Platform;
using Octopus.Platform.Linux;
using Octopus.Platform.MacOS;
using Octopus.Platform.Windows;
using Octopus.Remote.Client;
using Octopus.Remote.Host;
using Octopus.Remote.Protocol;
using Octopus.Remote.Security;
using Octopus.Remote.Transport;
using Octopus.Runtime.Headless;
using Octopus.Storage;
using Octopus.Terminal;
using Octopus.Terminal.MiniPty;
using Xunit;

namespace Octopus.Cli.Tests;

public sealed class HeadlessAcpTests
{
    private static readonly TimeSpan TestTimeout = TimeSpan.FromSeconds(10);

    [Fact]
    public void BuildHello_advertises_acp_gui_v2_history_inbox_and_upload_capabilities()
    {
        var hello = HeadlessHostRuntime.BuildHello();
        Assert.Contains(RemoteMethods.CapabilityWorkspace, hello.Capabilities);
        Assert.Contains(RemoteMethods.CapabilityAcpGui, hello.Capabilities);
        Assert.Contains(RemoteMethods.CapabilityAcpV2, hello.Capabilities);
        Assert.Contains(RemoteMethods.CapabilityAcpHistory, hello.Capabilities);
        Assert.Contains(RemoteMethods.CapabilityAcpInbox, hello.Capabilities);
        Assert.Contains(RemoteMethods.CapabilityUpload, hello.Capabilities);
        Assert.Null(hello.TerminalBuild);
    }

    [Fact]
    public async Task ListAgents_and_CreateItem_expose_SupportsAcp_and_enforce_surface_boundaries()
    {
        await using var fixture = await TestFixture.CreateAsync();

        var agents = await fixture.Workspace.ListAgentsAsync();
        var acpAgent = Assert.Single(agents, a => a.Id == "fake-acp");
        var termAgent = Assert.Single(agents, a => a.Id == "fake-term");

        Assert.True(acpAgent.SupportsAcp);
        Assert.Equal(ItemSurfaces.Gui, acpAgent.DefaultSurface);
        Assert.Single(acpAgent.Models, m => m.Id == "model-a");

        Assert.False(termAgent.SupportsAcp);
        Assert.Equal(ItemSurfaces.Terminal, termAgent.DefaultSurface);

        // Creating a GUI item for an ACP-capable agent succeeds and returns Surface = "gui".
        var guiItem = await fixture.Workspace.CreateItemAsync(new CreateItemMessage
        {
            ProjectId = fixture.Project.Id,
            Kind = ItemKinds.Agent,
            AgentId = "fake-acp",
            Surface = ItemSurfaces.Gui,
        });
        Assert.Equal(ItemSurfaces.Gui, guiItem.Surface);

        // Creating a GUI item for a terminal-only agent is refused with NotAllowed.
        var ex = await Assert.ThrowsAsync<RemoteException>(() => fixture.Workspace.CreateItemAsync(new CreateItemMessage
        {
            ProjectId = fixture.Project.Id,
            Kind = ItemKinds.Agent,
            AgentId = "fake-term",
            Surface = ItemSurfaces.Gui,
        }));
        Assert.Equal(RemoteMethods.NotAllowed, ex.Code);

        // Terminal attach on a GUI item is refused.
        var termAttachEx = await Assert.ThrowsAsync<RemoteException>(() => fixture.Workspace.AttachAsync(
            guiItem.Id, 80, 24, nativeSnapshot: false, claimSize: false, new NoopSink()));
        Assert.Equal(RemoteMethods.NotAllowed, termAttachEx.Code);

        // Conversation attach on a terminal item is refused.
        var termItem = await fixture.Workspace.CreateItemAsync(new CreateItemMessage
        {
            ProjectId = fixture.Project.Id,
            Kind = ItemKinds.Agent,
            AgentId = "fake-term",
            Surface = ItemSurfaces.Terminal,
        });
        Assert.Equal(ItemSurfaces.Terminal, termItem.Surface);
        var acpAttachEx = await Assert.ThrowsAsync<RemoteException>(() =>
            fixture.Workspace.AttachConversationAsync(termItem.Id, _ => { }));
        Assert.Equal(RemoteMethods.NotAllowed, acpAttachEx.Code);
    }

    [Fact]
    public async Task Headless_acp_conversation_streams_turns_handles_permissions_questions_options_queue_history_and_uploads()
    {
        await using var fixture = await TestFixture.CreateAsync();

        var item = await fixture.Workspace.CreateItemAsync(new CreateItemMessage
        {
            ProjectId = fixture.Project.Id,
            Kind = ItemKinds.Agent,
            AgentId = "fake-acp",
            Surface = ItemSurfaces.Gui,
            Prompt = "initial hello",
        });

        var updates = new ConcurrentQueue<AcpUpdateMessage>();
        var signal = new SemaphoreSlim(0);
        using var attachment = await fixture.Workspace.AttachConversationAsync(item.Id, u =>
        {
            updates.Enqueue(u);
            signal.Release();
        });

        // Wait for startup + initial prompt completion.
        await WaitUntilAsync(
            () => fixture.SessionFactory.LastSession is { CompletedPromptCount: >= 1 }
                && updates.Any(u => u.State == AcpStates.Ready && u.Upserts.Any(e => e.Kind == AcpEntryKinds.Assistant && !e.IsStreaming)),
            signal);

        var fakeSession = fixture.SessionFactory.LastSession!;
        Assert.Equal("initial hello", fakeSession.Prompts[0].Text);

        // Upload an attachment and verify it arrives on the next prompt.
        var uploadBytes = Encoding.UTF8.GetBytes("hello file");
        var uploadedPath = await fixture.Workspace.UploadAsync(item.Id, "up1", "note.txt", uploadBytes, last: true);
        Assert.NotNull(uploadedPath);
        Assert.True(File.Exists(uploadedPath!));

        // Next prompt triggers a permission card + question card + tool call + streaming text.
        fakeSession.NextPromptHandler = async (_, _, ct) =>
        {
            fakeSession.Emit(new AcpTextDeltaEvent("reasoning", "thinking...", null));
            fakeSession.Emit(new AcpTextDeltaEvent("assistant", "Checking file. ", null));
            fakeSession.Emit(new AcpToolCallEvent(new AcpToolCallUpdate
            {
                ToolCallId = "tc1",
                Title = "Read note.txt",
                Kind = "read",
                Status = "completed",
                Stdout = "hello file",
            }));
            fakeSession.Emit(new AcpPlanEvent([new AcpPlanEntry { Id = "p1", Content = "Verify file", Status = "completed" }]));

            var chosenOption = await fakeSession.Callbacks.OnPermissionRequest!(new AcpPermissionRequest
            {
                RequestId = "perm1",
                ToolCall = new AcpToolCallUpdate { ToolCallId = "tc2", Title = "Run build", Command = "dotnet build" },
                Options =
                [
                    new AcpPermissionOption { OptionId = "allow_once", Name = "Allow once", Kind = "allow_once" },
                    new AcpPermissionOption { OptionId = "reject_once", Name = "Reject", Kind = "reject_once" },
                ],
            }, ct);
            Assert.Equal("allow_once", chosenOption);

            var formReply = await fakeSession.Callbacks.OnFormElicitationRequest!(new AcpQuestionRequest
            {
                RequestId = "q1",
                Title = "Pick target",
                Questions =
                [
                    new AcpQuestionItem
                    {
                        Id = "env",
                        Prompt = "Which env?",
                        Options = [new AcpQuestionOption { Id = "prod", Label = "Production" }],
                    },
                ],
            }, ct);
            Assert.Equal(AcpElicitationAction.Accept, formReply.Action);
            Assert.Equal(["prod"], formReply.Answers!["env"]);

            fakeSession.Emit(new AcpTextDeltaEvent("assistant", "All done!", null));
            return new AcpPromptResult { StopReason = "end_turn" };
        };

        await fixture.Workspace.PromptAsync(new AcpPromptMessage
        {
            ItemId = item.Id,
            Text = "run check",
            Attachments = [uploadedPath!],
        });

        // Wait for permission card to appear in ListPendingApprovalsAsync.
        IReadOnlyList<PendingApprovalMessage> pending = [];
        await WaitUntilAsync(async () =>
        {
            pending = await fixture.Workspace.ListPendingApprovalsAsync();
            return pending.Count == 1;
        }, signal);

        Assert.Equal(item.Id, pending[0].ItemId);
        Assert.Equal("Run build", pending[0].Title);
        Assert.Equal("dotnet build", pending[0].Detail);

        // Approve the permission card.
        await fixture.Workspace.RespondAsync(new AcpRespondMessage
        {
            ItemId = item.Id,
            EntryId = pending[0].EntryId,
            OptionId = "allow_once",
        });

        // Wait for question card update and answer it.
        AcpEntryMessage? questionEntry = null;
        await WaitUntilAsync(() =>
        {
            questionEntry = updates.SelectMany(u => u.Upserts).FirstOrDefault(e => e.Kind == AcpEntryKinds.Question && e.Question is { IsResolved: false });
            return questionEntry is not null;
        }, signal);

        await fixture.Workspace.RespondAsync(new AcpRespondMessage
        {
            ItemId = item.Id,
            EntryId = questionEntry!.Id,
            Answers = new Dictionary<string, List<string>> { ["env"] = ["prod"] },
        });

        // Wait for second prompt to complete.
        await WaitUntilAsync(() => fakeSession.CompletedPromptCount >= 2, signal);
        Assert.NotNull(fakeSession.Prompts[1].Attachments);
        Assert.Equal("note.txt", Assert.Single(fakeSession.Prompts[1].Attachments!).DisplayName);

        // Option switching (model + mobile mode-mirrored permission).
        await fixture.Workspace.SetConversationOptionAsync(new AcpSetOptionMessage
        {
            ItemId = item.Id,
            Kind = AcpOptionKinds.Model,
            Value = "model-b",
        });
        Assert.Equal("model-b", fakeSession.SelectedModelId);

        await fixture.Workspace.SetConversationOptionAsync(new AcpSetOptionMessage
        {
            ItemId = item.Id,
            Kind = AcpOptionKinds.Mode,
            Value = PermissionModes.AcceptEdits,
        });
        Assert.Equal(PermissionModes.AcceptEdits, fakeSession.Callbacks.GetActivePermissionMode!());

        // History pagination returns entries in oldest-first order.
        var fullPage = await fixture.Workspace.ReadConversationHistoryAsync(new AcpHistoryRequestMessage
        {
            ItemId = item.Id,
            Limit = 2,
        });
        Assert.Equal(2, fullPage.Entries.Count);
        Assert.True(fullPage.HasEarlier);

        var olderPage = await fixture.Workspace.ReadConversationHistoryAsync(new AcpHistoryRequestMessage
        {
            ItemId = item.Id,
            BeforeId = fullPage.Entries[0].Id,
            Limit = 10,
        });
        Assert.NotEmpty(olderPage.Entries);
        Assert.False(olderPage.HasEarlier);

        // Removing the item closes the conversation and deletes its uploaded files.
        await fixture.Workspace.RemoveItemAsync(item.Id);
        Assert.False(File.Exists(uploadedPath!));
    }

    [Fact]
    public async Task Remote_client_connects_to_cli_host_and_runs_gui_session_end_to_end()
    {
        await using var fixture = await TestFixture.CreateAsync();

        var hostIdentity = DeviceIdentity.Create();
        var mobileIdentity = DeviceIdentity.Create();
        var pairedStore = new PairedPeerStore(null);

        await using var hostService = new RemoteHostService(
            hostIdentity,
            () => new DeviceDescription("CLI Server", DeviceKind.Desktop),
            pairedStore,
            fixture.Workspace,
            HeadlessHostRuntime.BuildHello())
        {
            AutoTrustPeer = (key, _, _) => Task.FromResult(key.Equals(mobileIdentity.PublicKey)),
        };

        var (mobileEnd, hostEnd) = InMemoryTransport.CreatePair();
        var serveTask = hostService.ServeAsync(hostEnd);

        var mobileHello = new HelloMessage
        {
            Protocol = RemoteProtocol.Version,
            MinProtocol = 1,
            MaxProtocol = RemoteProtocol.Version,
            AppVersion = "1.0.test",
            Capabilities =
            [
                RemoteMethods.CapabilityWorkspace,
                RemoteMethods.CapabilityAcpGui,
                RemoteMethods.CapabilityAcpV2,
                RemoteMethods.CapabilityAcpHistory,
                RemoteMethods.CapabilityAcpInbox,
                RemoteMethods.CapabilityUpload,
            ],
        };

        await using var client = await RemoteHostClient.ConnectAsync(
            mobileEnd,
            mobileIdentity,
            new DeviceDescription("Phone", DeviceKind.Phone),
            PeerExpectation.Paired(hostIdentity.PublicKey),
            mobileHello);

        Assert.True(client.SupportsAcpGui);
        Assert.True(client.SupportsAcpV2);
        Assert.True(client.SupportsAcpInbox);

        var agents = await client.ListAgentsAsync();
        var acpAgent = Assert.Single(agents, a => a.Id == "fake-acp");
        Assert.True(acpAgent.SupportsAcp);

        var created = await client.CreateItemAsync(new CreateItemMessage
        {
            ProjectId = fixture.Project.Id,
            Kind = ItemKinds.Agent,
            AgentId = "fake-acp",
            Surface = ItemSurfaces.Gui,
        });
        Assert.Equal(ItemSurfaces.Gui, created.Surface);

        var wireUpdates = new ConcurrentQueue<AcpUpdateMessage>();
        var signal = new SemaphoreSlim(0);
        client.AcpUpdated += u =>
        {
            wireUpdates.Enqueue(u);
            signal.Release();
        };

        var snapshot = await client.AttachConversationAsync(created.Id);
        Assert.Equal(AcpProtocolVersions.V2, snapshot.ProtocolVersion);
        Assert.Equal("Fake ACP", snapshot.AgentName);

        await WaitUntilAsync(() => wireUpdates.Any(u => u.State == AcpStates.Ready), signal);

        await client.SendPromptAsync(created.Id, "ping from phone");

        await WaitUntilAsync(() =>
            wireUpdates.Any(u => u.Upserts.Any(e => e.Kind == AcpEntryKinds.Assistant && !e.IsStreaming && (e.Text?.Contains("Echo: ping from phone", StringComparison.Ordinal) ?? false))),
            signal);

        await client.DetachConversationAsync(created.Id);
        await hostService.DisposeAsync();
        await serveTask.WaitAsync(TestTimeout);
    }

    [Fact]
    public async Task Queue_management_cancel_turn_and_auth_error_recovery_work_cleanly()
    {
        await using var fixture = await TestFixture.CreateAsync();

        var item = await fixture.Workspace.CreateItemAsync(new CreateItemMessage
        {
            ProjectId = fixture.Project.Id,
            Kind = ItemKinds.Agent,
            AgentId = "fake-acp",
            Surface = ItemSurfaces.Gui,
        });

        var updates = new ConcurrentQueue<AcpUpdateMessage>();
        var signal = new SemaphoreSlim(0);
        var turnStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.SessionFactory.NextStartException = new AcpAuthRequiredException(
            "Sign in required",
            [new AcpAuthMethod { Id = "oauth", Name = "OAuth" }]);

        using var attachment = await fixture.Workspace.AttachConversationAsync(item.Id, u =>
        {
            updates.Enqueue(u);
            signal.Release();
        });

        // Initial startup fails with auth error -> State transitions to Error with actionable message.
        await WaitUntilAsync(() => updates.Any(u => u.State == AcpStates.Error && (u.ErrorText?.Contains("OAuth", StringComparison.Ordinal) ?? false)), signal);

        // Next prompt triggers reconnect, succeeds, and holds Turn 1 open so we can exercise queue + cancel.
        fixture.SessionFactory.OnCreate = session =>
        {
            session.NextPromptHandler = async (_, _, ct) =>
            {
                turnStarted.TrySetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, ct);
                return new AcpPromptResult { StopReason = "end_turn" };
            };
        };

        await fixture.Workspace.PromptAsync(new AcpPromptMessage { ItemId = item.Id, Text = "turn 1" });
        await turnStarted.Task.WaitAsync(TestTimeout);

        await fixture.Workspace.PromptAsync(new AcpPromptMessage { ItemId = item.Id, Text = "queued A" });
        await fixture.Workspace.PromptAsync(new AcpPromptMessage { ItemId = item.Id, Text = "queued B" });
        await fixture.Workspace.PromptAsync(new AcpPromptMessage { ItemId = item.Id, Text = "queued C" });

        List<AcpQueuedPromptMessage>? latestQueue = null;
        await WaitUntilAsync(() =>
        {
            latestQueue = updates.LastOrDefault(u => u.QueuedPrompts is { Count: 3 })?.QueuedPrompts;
            return latestQueue is { Count: 3 };
        }, signal);

        // Remove queued B and move queued C above queued A.
        var queuedB = Assert.Single(latestQueue!, q => q.Text == "queued B");
        var queuedC = Assert.Single(latestQueue!, q => q.Text == "queued C");
        await fixture.Workspace.ManageQueueAsync(new AcpQueueActionMessage { ItemId = item.Id, Action = AcpQueueActions.Remove, PromptId = queuedB.Id });
        await fixture.Workspace.ManageQueueAsync(new AcpQueueActionMessage { ItemId = item.Id, Action = AcpQueueActions.MoveUp, PromptId = queuedC.Id });

        // Cancel Turn 1 -> marked manual_stop, then queued C runs before queued A.
        await fixture.Workspace.CancelTurnAsync(item.Id);

        var session = fixture.SessionFactory.LastSession!;
        await WaitUntilAsync(() => session.CompletedPromptCount >= 2 && updates.Any(u => u.Upserts.Any(e => e.StopKind == AcpStopKinds.ManualStop)), signal);
        Assert.True(session.CancelCalled);
        Assert.Equal(["turn 1", "queued C", "queued A"], session.Prompts.Select(static p => p.Text).ToArray());
    }

    [Fact]
    public async Task CreateItem_and_attach_apply_global_default_model_when_request_model_is_blank()
    {
        await using var fixture = await TestFixture.CreateAsync();
        fixture.Settings.Update(s => s.Agents.DefaultModel = "model-b");

        var item = await fixture.Workspace.CreateItemAsync(new CreateItemMessage
        {
            ProjectId = fixture.Project.Id,
            Kind = ItemKinds.Agent,
            AgentId = "fake-acp",
            Surface = ItemSurfaces.Gui,
            Title = "Delegated Global Default",
            Model = "   ",
        });

        Assert.Null(item.Model);

        using var signal = new SemaphoreSlim(0);
        var updates = new List<AcpUpdateMessage>();
        using var attachment = await fixture.Workspace.AttachConversationAsync(item.Id, update =>
        {
            lock (updates) updates.Add(update);
            signal.Release();
        });

        await WaitUntilAsync(() =>
        {
            lock (updates)
            {
                return updates.Any(u => u.State == AcpStates.Ready);
            }
        }, signal);

        Assert.Equal("model-b", fixture.SessionFactory.LastSession?.SelectedModelId);
    }

    [Fact]
    public void Mention_context_block_orders_entries_escapes_attributes_and_keeps_the_tool_hints()
    {
        var block = CollabMentionContext.Build(
        [
            new CollabMentionContextEntry(
                CollabMentionKinds.Session, "s1", "@Claude \"Lead\"",
                AgentId: "claude", Surface: "gui", Status: "working", Branch: "feat/login"),
            new CollabMentionContextEntry(CollabMentionKinds.Agent, "codex", "@Codex"),
            new CollabMentionContextEntry(
                CollabMentionKinds.DeviceAgent, "mac/claude", "@Mac/Claude", DeviceName: "MacBook Pro"),
        ]);

        Assert.StartsWith(Environment.NewLine + "<octopus-mentions>", block, StringComparison.Ordinal);
        Assert.Contains("<session order=\"1\" id=\"s1\" label=\"@Claude &quot;Lead&quot;\" agent=\"claude\" surface=\"gui\" status=\"working\" branch=\"feat/login\" />", block, StringComparison.Ordinal);
        Assert.Contains("<agent order=\"2\" id=\"codex\" label=\"@Codex\" action=\"delegate_or_spawn\" />", block, StringComparison.Ordinal);
        Assert.Contains("<device-agent order=\"3\" device_id=\"mac\" device=\"MacBook Pro\" agent=\"claude\" label=\"@Mac/Claude\" action=\"delegate\" />", block, StringComparison.Ordinal);
        // Host-neutral: the hint names the tools but not their arguments, which differ between hosts.
        Assert.Contains("send_message or read_session with a <session>'s id", block, StringComparison.Ordinal);
        Assert.DoesNotContain("target_session_id", block, StringComparison.Ordinal);
        Assert.Contains("delegate_task(target=<agent>, device=<device_id>", block, StringComparison.Ordinal);
        Assert.EndsWith("</octopus-mentions>", block, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Headless_prompt_resolves_inline_session_mentions_into_the_context_block_without_changing_the_visible_turn()
    {
        await using var fixture = await TestFixture.CreateAsync();

        var item = await fixture.Workspace.CreateItemAsync(new CreateItemMessage
        {
            ProjectId = fixture.Project.Id,
            Kind = ItemKinds.Agent,
            AgentId = "fake-acp",
            Surface = ItemSurfaces.Gui,
            Prompt = "initial hello",
        });
        var peer = await fixture.Workspace.CreateItemAsync(new CreateItemMessage
        {
            ProjectId = fixture.Project.Id,
            Kind = ItemKinds.Agent,
            AgentId = "fake-acp",
            Surface = ItemSurfaces.Gui,
            Title = "Reviewer",
        });

        var updates = new ConcurrentQueue<AcpUpdateMessage>();
        var signal = new SemaphoreSlim(0);
        using var attachment = await fixture.Workspace.AttachConversationAsync(item.Id, u =>
        {
            updates.Enqueue(u);
            signal.Release();
        });
        await WaitUntilAsync(() => fixture.SessionFactory.LastSession is { CompletedPromptCount: >= 1 }, signal);

        const string prompt = "请 @Fake ACP（Reviewer） 看一下";
        await fixture.Workspace.PromptAsync(new AcpPromptMessage
        {
            ItemId = item.Id,
            Text = prompt,
            Mentions =
            [
                new AcpMentionMessage
                {
                    Kind = CollabMentionKinds.Session,
                    TargetId = peer.Id,
                    Text = "@Fake ACP（Reviewer）",
                    AgentId = "fake-acp",
                },
            ],
        });

        await WaitUntilAsync(() => fixture.SessionFactory.LastSession is { CompletedPromptCount: >= 2 }, signal);
        var sent = fixture.SessionFactory.LastSession!.Prompts[^1].Text;
        Assert.StartsWith(prompt, sent, StringComparison.Ordinal);
        Assert.Contains("<octopus-mentions>", sent, StringComparison.Ordinal);
        Assert.Contains($"id=\"{peer.Id}\"", sent, StringComparison.Ordinal);
        Assert.Contains("label=\"@Fake ACP（Reviewer）\"", sent, StringComparison.Ordinal);
        Assert.Contains("status=\"idle\"", sent, StringComparison.Ordinal);

        // The person's turn keeps exactly what they wrote; the block is model context only.
        var history = await fixture.Workspace.ReadConversationHistoryAsync(new AcpHistoryRequestMessage
        {
            ItemId = item.Id,
            Limit = 10,
        });
        var userTurn = Assert.Single(history.Entries, e => e.Kind == AcpEntryKinds.User && e.Text == prompt);
        Assert.Equal(prompt, userTurn.Text);
    }

    private static async Task WaitUntilAsync(Func<bool> condition, SemaphoreSlim signal)
    {
        using var cts = new CancellationTokenSource(TestTimeout);
        while (!condition())
        {
            await signal.WaitAsync(TimeSpan.FromMilliseconds(50), cts.Token);
        }
    }

    private static async Task WaitUntilAsync(Func<Task<bool>> condition, SemaphoreSlim signal)
    {
        using var cts = new CancellationTokenSource(TestTimeout);
        while (!await condition())
        {
            await signal.WaitAsync(TimeSpan.FromMilliseconds(50), cts.Token);
        }
    }

    private sealed class TestFixture : IAsyncDisposable
    {
        private readonly ServiceProvider _services;
        public string TempDir { get; }
        public Project Project { get; }
        public FakeAcpSessionFactory SessionFactory { get; }
        public HeadlessHostWorkspace Workspace { get; }
        public ISettingsStore Settings => _services.GetRequiredService<ISettingsStore>();

        private TestFixture(ServiceProvider services, string tempDir, Project project, FakeAcpSessionFactory sessionFactory, HeadlessHostWorkspace workspace)
        {
            _services = services;
            TempDir = tempDir;
            Project = project;
            SessionFactory = sessionFactory;
            Workspace = workspace;
        }

        public static async Task<TestFixture> CreateAsync()
        {
            var tempDir = Directory.CreateTempSubdirectory("octopus-cli-acp-").FullName;
            var dataDir = Path.Combine(tempDir, "data");
            var projectDir = Path.Combine(tempDir, "repo");
            Directory.CreateDirectory(dataDir);
            Directory.CreateDirectory(projectDir);

            var acpDef = new AgentDefinition
            {
                Id = "fake-acp",
                Name = "Fake ACP",
                Acp = new AgentAcpDefinition
                {
                    Mode = "native",
                    Dialect = "generic",
                    Args = ["acp"],
                    PermissionStrategy = AcpPermissionStrategy.ClientApproval,
                },
                Capabilities = new AgentCapabilities
                {
                    Model = new ModelCapability
                    {
                        Options =
                        [
                            new AgentOption { Id = "model-a", Label = "Model A" },
                            new AgentOption { Id = "model-b", Label = "Model B" },
                        ],
                    },
                },
            };

            var termDef = new AgentDefinition
            {
                Id = "fake-term",
                Name = "Fake Terminal",
            };

            var services = new ServiceCollection();
            if (OperatingSystem.IsMacOS()) services.AddMacOSPlatform();
            else if (OperatingSystem.IsWindows()) services.AddWindowsPlatform();
            else services.AddLinuxPlatform();

            var paths = new FixedAppPaths(dataDir);
            services.Replace(ServiceDescriptor.Singleton<IAppPaths>(paths));
            services.Replace(ServiceDescriptor.Singleton<ISecretStore>(new FileSecretStore(paths)));
            services.Replace(ServiceDescriptor.Singleton<IExecutableLocator>(new FakeExecutableLocator()));
            services.Replace(ServiceDescriptor.Singleton<ILoginEnvironment>(new FakeLoginEnvironment()));

            services.AddSingleton<IProjectStore, JsonProjectStore>();
            services.AddSingleton<ISettingsStore, JsonSettingsStore>();
            services.AddSingleton<IAccountStore, JsonAccountStore>();
            services.AddSingleton<IProviderStore, JsonProviderStore>();
            services.AddSingleton<IFileTreeService, FileTreeService>();
            services.AddSingleton<IGitService, GitService>();
            services.AddOctopusAgents();
            services.AddOctopusAcp();
            services.AddOctopusTerminal();
            services.AddMiniPtyTerminal();

            var sessionFactory = new FakeAcpSessionFactory();
            services.Replace(ServiceDescriptor.Singleton<IAgentCatalog>(new FakeAgentCatalog([acpDef, termDef])));
            services.Replace(ServiceDescriptor.Singleton<IAgentScanner>(new FakeAgentScanner([
                new AgentInstallation { AgentId = "fake-acp", Path = "/usr/local/bin/fake-acp", Version = "1.0.0" },
                new AgentInstallation { AgentId = "fake-term", Path = "/usr/local/bin/fake-term", Version = "1.0.0" },
            ])));
            services.Replace(ServiceDescriptor.Singleton<IAcpSessionFactory>(sessionFactory));
            services.Replace(ServiceDescriptor.Singleton<IAgentBackendResolver>(new FakeBackendResolver()));
            services.AddSingleton<HeadlessAcpManager>();
            services.AddSingleton<HeadlessHostWorkspace>();

            var provider = services.BuildServiceProvider();
            var settingsStore = provider.GetRequiredService<ISettingsStore>();
            settingsStore.Load();
            settingsStore.Update(s => s.Agents.DefaultSurface = AgentSurface.Gui);
            settingsStore.Flush();

            var project = new Project { Id = "proj1", Name = "repo", Path = projectDir, Items = [] };
            var projectStore = provider.GetRequiredService<IProjectStore>();
            await projectStore.SaveAsync(new ProjectsDocument { Projects = [project] });

            var workspace = provider.GetRequiredService<HeadlessHostWorkspace>();
            await workspace.InitializeAsync();
            return new TestFixture(provider, tempDir, project, sessionFactory, workspace);
        }

        public async ValueTask DisposeAsync()
        {
            await _services.DisposeAsync();
            try { Directory.Delete(TempDir, recursive: true); } catch { }
        }
    }

    private sealed class FakeAcpSessionFactory : IAcpSessionFactory
    {
        public FakeAcpSession? LastSession { get; private set; }
        public Exception? NextStartException { get; set; }
        public Action<FakeAcpSession>? OnCreate { get; set; }

        public IAcpSession Create(AcpLaunchPlan plan, AcpSessionCallbacks callbacks)
        {
            var startEx = NextStartException;
            NextStartException = null;
            var session = new FakeAcpSession(plan, callbacks) { StartException = startEx };
            OnCreate?.Invoke(session);
            LastSession = session;
            return session;
        }
    }

    private sealed class FakeAcpSession(AcpLaunchPlan plan, AcpSessionCallbacks callbacks) : IAcpSession
    {
        private readonly TaskCompletionSource _exited = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _completedPrompts;

        public AcpSessionCallbacks Callbacks { get; } = callbacks;
        public Exception? StartException { get; init; }
        public bool CancelCalled { get; private set; }
        public List<(string Text, IReadOnlyList<AcpPromptAttachment>? Attachments)> Prompts { get; } = [];
        public Func<string, IReadOnlyList<AcpPromptAttachment>?, CancellationToken, Task<AcpPromptResult>>? NextPromptHandler { get; set; }
        public string? SelectedModelId { get; private set; } = "model-a";
        public int CompletedPromptCount => Volatile.Read(ref _completedPrompts);

        public event Action<AcpRuntimeEvent>? EventReceived;
        public bool IsConnected { get; private set; }
        public Task ProcessExited => _exited.Task;
        public string? SessionId { get; private set; }
        public AcpInitializeResult? Initialized { get; private set; }
        public AcpSessionModeState? Modes => null;
        public IReadOnlyList<AcpSessionConfigOption> ConfigOptions => [];
        public AcpSessionModelState? Models => new()
        {
            CurrentModelId = SelectedModelId ?? "model-a",
            AvailableModels =
            [
                new AcpModelInfo { ModelId = "model-a", Name = "Model A" },
                new AcpModelInfo { ModelId = "model-b", Name = "Model B" },
            ],
        };
        public IReadOnlyList<AcpAvailableCommand> AvailableCommands => [new AcpAvailableCommand { Name = "review", Description = "Review changes" }];
        public IAcpDialect Dialect => GenericAcpDialect.Instance;
        public string SourceLabel => plan.SourceLabel;

        public void Emit(AcpRuntimeEvent evt) => EventReceived?.Invoke(evt);

        public Task<AcpSessionStartResult> StartAsync(string workingDirectory, IReadOnlyList<string>? additionalDirectories = null, string? resumeSessionId = null, CancellationToken cancellationToken = default)
        {
            if (StartException is not null)
            {
                return Task.FromException<AcpSessionStartResult>(StartException);
            }

            IsConnected = true;
            SessionId = "sess-1";
            Initialized = new AcpInitializeResult();
            return Task.FromResult(new AcpSessionStartResult
            {
                Kind = "new",
                SessionId = SessionId,
                Models = Models,
            });
        }

        public async Task<AcpPromptResult> PromptAsync(string text, IReadOnlyList<AcpPromptAttachment>? attachments = null, CancellationToken cancellationToken = default)
        {
            Prompts.Add((text, attachments));
            var handler = NextPromptHandler;
            NextPromptHandler = null;
            AcpPromptResult result;
            if (handler is not null)
            {
                result = await handler(text, attachments, cancellationToken);
            }
            else
            {
                Emit(new AcpTextDeltaEvent("assistant", $"Echo: {text}", null));
                result = new AcpPromptResult { StopReason = "end_turn" };
            }
            Interlocked.Increment(ref _completedPrompts);
            return result;
        }

        public Task CancelAsync()
        {
            CancelCalled = true;
            return Task.CompletedTask;
        }
        public Task SetModeAsync(string modeId, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task SetModelAsync(string modelId, CancellationToken cancellationToken = default)
        {
            SelectedModelId = modelId;
            return Task.CompletedTask;
        }

        public Task SetConfigOptionAsync(string configId, string value, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task SetBooleanConfigOptionAsync(string configId, bool value, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task AuthenticateAsync(string methodId, IReadOnlyDictionary<string, string>? meta = null, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task LogoutAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<AcpSessionListResult> ListSessionsAsync(string? workingDirectory = null, string? cursor = null, CancellationToken cancellationToken = default) => Task.FromResult(new AcpSessionListResult());
        public Task<AcpSessionStartResult> ForkSessionAsync(string? workingDirectory = null, string? cursorId = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<AcpSessionStartResult> ForkSessionInSeparateProcessAsync(string sourceSessionId, string workingDirectory, IReadOnlyDictionary<string, string?> environmentOverrides, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task CloseSessionAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task DeleteSessionAsync(string sessionId, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task ArchiveSessionAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public AcpTerminalSnapshot? TryGetTerminalSnapshot(string terminalId) => null;
        public string GetStderrSnapshot() => "";

        public ValueTask DisposeAsync()
        {
            IsConnected = false;
            _exited.TrySetResult();
            return ValueTask.CompletedTask;
        }
    }

    private sealed class FakeAgentCatalog(IReadOnlyList<AgentDefinition> defs) : IAgentCatalog
    {
        public IReadOnlyList<AgentDefinition> Definitions => defs;
        public event EventHandler? Changed { add { } remove { } }
        public AgentDefinition? Find(string agentId) => defs.FirstOrDefault(d => string.Equals(d.Id, agentId, StringComparison.OrdinalIgnoreCase));
        public void Reload() { }
    }

    private sealed class FakeAgentScanner(IReadOnlyList<AgentInstallation> installs) : IAgentScanner
    {
        public AgentScanResult Current { get; } = new() { Installations = [.. installs] };
        public bool IsScanning => false;
        public event EventHandler? Changed { add { } remove { } }
        public Task LoadCacheAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<AgentScanResult> ScanAsync(CancellationToken cancellationToken = default) => Task.FromResult(Current);
        public AgentInstallation? Find(string agentId) => installs.FirstOrDefault(i => string.Equals(i.AgentId, agentId, StringComparison.OrdinalIgnoreCase));
    }

    private sealed class FakeBackendResolver : IAgentBackendResolver
    {
        public string? ResolvePreferredBackendRef(AgentDefinition definition, AgentProfile profile, Project? project = null) => null;
        public string? DescribeBackend(AgentDefinition definition, string? backendRef) => null;
        public string? ResolveEffectiveAccountId(AgentDefinition definition, AgentProfile profile, Project? project = null, AgentLaunchOptions? launch = null) => null;
        public Task<ResolvedAgentBackend> ResolveAsync(AgentDefinition definition, AgentProfile profile, Project? project = null, AgentLaunchOptions? launch = null, CancellationToken cancellationToken = default, string? defaultModel = null) =>
            Task.FromResult(new ResolvedAgentBackend("", false, definition.Name, null, null, new Dictionary<string, string>(), [], null, []));
    }

    private sealed class FakeExecutableLocator : IExecutableLocator
    {
        public IReadOnlyList<string> FindAll(string name, string? pathVariable) => [$"/usr/local/bin/{name}"];
    }

    private sealed class FakeLoginEnvironment : ILoginEnvironment
    {
        public Task<IReadOnlyDictionary<string, string>> GetAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyDictionary<string, string>>(new Dictionary<string, string> { ["PATH"] = "/usr/local/bin:/usr/bin" });
    }

    private sealed class NoopSink : ISessionSink
    {
        public void Output(ulong position, ReadOnlySpan<byte> bytes) { }
        public void Resized(ulong position, int columns, int rows) { }
        public void Reset(ulong position) { }
        public void Exited(int? exitCode) { }
    }
}
