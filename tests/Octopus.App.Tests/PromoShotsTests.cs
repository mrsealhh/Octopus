using System.Text.Json;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Octopus.Acp.Protocol;
using Octopus.App.AgentGui;
using Octopus.App.Appearance;
using Octopus.App.Composition;
using Octopus.App.Launcher;
using Octopus.App.Services;
using Octopus.App.Shell;
using Octopus.App.Workspace;
using Octopus.Core.Agents;
using Octopus.Core.Terminals;
using Octopus.Storage;
using Octopus.Terminal;
using TKCode.Arc;
using TKCode.Arc.Localization;
using TKCode.Arc.Motion;
using Xunit;

namespace Octopus.App.Tests;

/// <summary>
/// Renders the real workbench to PNG for the promo film. These are capture fixtures, not assertions: they only run
/// when <c>OCTOPUS_PROMO_SHOTS</c> names an output folder, so CI never pays for them.
/// </summary>
public class PromoShotsTests
{
    private const int ShotWidth = 1920;
    private const int ShotHeight = 1200;

    private static string? Output => Environment.GetEnvironmentVariable("OCTOPUS_PROMO_SHOTS");

    /// <summary>Dark theme and English, the way the film is cut.</summary>
    private static void Prepare()
    {
        AppHost.Get<ISettingsStore>().Update(s =>
        {
            s.Appearance.Theme = "dark";
            s.Appearance.Language = LanguageTags.EnUS.ToString();
            s.Agents.DefaultSurface = AgentSurface.Gui;
        });
        ArcLanguage.Set(LanguageTags.EnUS);
        var theme = AppHost.Get<ThemeService>();
        ArcTheme.Apply(theme.ApplyStartupTheme);
        // Arc swaps its own tokens; the workbench brushes (side bar, title bar, status bar) are written into
        // Application.Resources separately and would otherwise keep the light values captured at app build.
        theme.ApplyDensityResources();
        Dispatcher.UIThread.RunJobs();
    }

    /// <summary>Runs the render loop until the entrance animations are done, then lays the window out again.</summary>
    private static void Settle(Window window, int milliseconds = 900)
    {
        var end = DateTime.UtcNow.AddMilliseconds(milliseconds);
        while (DateTime.UtcNow < end)
        {
            Frames.Pump();
            Thread.Sleep(8);
        }
        window.UpdateLayout();
        Frames.Pump();
    }

    private static void Save(Window window, string name)
    {
        var output = Output;
        if (string.IsNullOrEmpty(output)) return;
        Directory.CreateDirectory(output);
        Settle(window);
        Frames.Save(window, Path.Combine(output, name + ".png"));
    }

    /// <summary>A prompt that streams a plausible session: thoughts, tool calls with a diff, and a closing reply.</summary>
    private static void ScriptConversation(FakeAcpSessionFactory factory)
    {
        factory.ConfigureNext = session =>
        {
            session.Models = new AcpSessionModelState
            {
                CurrentModelId = "claude-opus-5-5",
                AvailableModels = [new AcpModelInfo { ModelId = "claude-opus-5-5", Name = "Opus 5.5" }],
            };
            session.PromptHandler = async (s, prompt, attachments, ct) =>
            {
                s.Emit(new AcpTextDeltaEvent("reasoning", "Reading the workspace, then I will wire the picker to the session.", null));
                await Task.Yield();
                s.Emit(new AcpToolCallEvent(new AcpToolCallUpdate
                {
                    ToolCallId = "tc-read",
                    Kind = "read",
                    Title = "Read AgentGuiTabViewModel.cs",
                    Status = "completed",
                    Locations = [new AcpToolLocation { Path = "src/Octopus.App/AgentGui/AgentGuiTabViewModel.cs" }],
                }));
                s.Emit(new AcpToolCallEvent(new AcpToolCallUpdate
                {
                    ToolCallId = "tc-grep",
                    Kind = "search",
                    Title = "Search for SwitchAgent",
                    Status = "completed",
                    RawInput = JsonSerializer.SerializeToElement(new { pattern = "SwitchAgent", glob = "*.cs" }),
                }));
                s.Emit(new AcpToolCallEvent(new AcpToolCallUpdate
                {
                    ToolCallId = "tc-edit",
                    Kind = "edit",
                    Title = "Edit AgentGuiTabViewModel.SwitchAgent.cs",
                    Status = "completed",
                    Diffs =
                    [
                        new AcpToolDiff
                        {
                            Path = "src/Octopus.App/AgentGui/AgentGuiTabViewModel.SwitchAgent.cs",
                            OldText = "public void SwitchAgent(string agentId)\n{\n    _session = null;\n}",
                            NewText = "public async Task SwitchAgentAsync(string agentId, string modelId)\n{\n    await _session.StopAsync();\n    _session = await _factory.CreateAsync(agentId, modelId);\n}",
                        },
                    ],
                }));
                s.Emit(new AcpUsageEvent(new AcpContextUsage { Used = 48200, Size = 200000 }));
                s.Emit(new AcpTextDeltaEvent(
                    "assistant",
                    "The picker now rebinds the live session instead of restarting the process.\n\n- **Provider switch** keeps the transcript\n- New model applies to the next turn\n- No orphaned stdio pipes",
                    null));
                return new AcpPromptResult { StopReason = "end_turn" };
            };
        };
    }

    /// <summary>The workbench with a live agent conversation in the middle.</summary>
    private static (MainWindow Window, AgentGuiTabViewModel Vm) OpenWorkbench(Action<FakeAcpSession>? script = null)
    {
        Prepare();
        ScriptConversation(AppHost.Get<FakeAcpSessionFactory>());
        if (script is not null)
        {
            var configure = AppHost.Get<FakeAcpSessionFactory>().ConfigureNext!;
            AppHost.Get<FakeAcpSessionFactory>().ConfigureNext = session =>
            {
                configure(session);
                script(session);
            };
        }

        var window = new MainWindow { Width = ShotWidth, Height = ShotHeight };
        // Stills, not motion: every spring jumps straight to its resting value so nothing is caught mid-crossfade.
        ArcMotion.SetLevel(window, ArcMotionLevel.Off);
        window.Show();
        var project = AppHost.Get<IProjectService>().AddProject("/Users/token/code/Octopus/Octopus", "Octopus");
        Dispatcher.UIThread.RunJobs();
        var item = AppHost.Get<IItemOpener>().OpenAgent("claude")!;
        Dispatcher.UIThread.RunJobs();

        var view = Assert.IsType<AgentGuiTabView>(AppHost.Get<ITabContentRegistry>().GetOrCreate(project, item));
        var vm = Assert.IsType<AgentGuiTabViewModel>(view.DataContext);
        Assert.True(Frames.Until(() => vm.State == AgentGuiState.Ready, milliseconds: 8000));
        return (window, vm);
    }

    [AvaloniaFact]
    public async Task Workbench()
    {
        if (string.IsNullOrEmpty(Output)) return;
        var (window, vm) = OpenWorkbench();
        try
        {
            vm.InputText = "Switch the model picker to rebind the live session instead of restarting it.";
            await vm.SendPromptAsync();
            Frames.Until(() => vm.Timeline.OfType<AssistantTurnItem>().Any(t => !t.IsStreaming && t.MarkdownText.Length > 0),
                milliseconds: 8000);
            Save(window, "workbench");
        }
        finally
        {
            window.Close();
            Dispatcher.UIThread.RunJobs();
        }
    }

    /// <summary>The "+" launcher: the built-in agent catalogue at first level.</summary>
    [AvaloniaFact]
    public void Launcher()
    {
        if (string.IsNullOrEmpty(Output)) return;
        var (window, _) = OpenWorkbench();
        try
        {
            Settle(window);
            var shell = window.GetVisualDescendants().OfType<ShellView>().Single();
            var anchor = shell.GetVisualDescendants().OfType<Control>()
                .FirstOrDefault(c => c.Name == "StripAddButton" || c.GetType().Name == "StripAddButton");
            var target = anchor ?? shell;
            LauncherRequest.Raise(target);
            Dispatcher.UIThread.RunJobs();
            Settle(window, 500);
            Frames.Save(window, Path.Combine(Output, "launcher.png"));
        }
        finally
        {
            window.Close();
            Dispatcher.UIThread.RunJobs();
        }
    }

    /// <summary>The approval moment: the agent asks before it runs anything outside the sandbox.</summary>
    [AvaloniaFact]
    public void Approval()
    {
        if (string.IsNullOrEmpty(Output)) return;
        var (window, vm) = OpenWorkbench(session =>
        {
            session.PromptHandler = async (s, prompt, attachments, ct) =>
            {
                s.Emit(new AcpTextDeltaEvent("reasoning", "The fix is in. I need to publish the bundle before I report back.", null));
                await Task.Yield();
                s.Emit(new AcpToolCallEvent(new AcpToolCallUpdate
                {
                    ToolCallId = "tc-build",
                    Kind = "execute",
                    Title = "dotnet publish src/Octopus.App -c Release -r osx-arm64",
                    Command = "dotnet publish src/Octopus.App -c Release -r osx-arm64",
                    Status = "pending",
                }));
                // Never answered: the card stays up, which is the frame the film holds on.
                await s.Callbacks.OnPermissionRequest!(new AcpPermissionRequest
                {
                    RequestId = "publish",
                    SessionId = s.SessionId!,
                    ToolCall = new AcpToolCallUpdate
                    {
                        ToolCallId = "tc-publish",
                        Kind = "execute",
                        Title = "Run dotnet publish",
                        Command = "dotnet publish src/Octopus.App -c Release -r osx-arm64",
                    },
                    Options =
                    [
                        new AcpPermissionOption { OptionId = "allow_once", Name = "Allow once", Kind = "allow_once" },
                        new AcpPermissionOption { OptionId = "allow_always", Name = "Always allow", Kind = "allow_always" },
                    ],
                }, ct);
                return new AcpPromptResult { StopReason = "end_turn" };
            };
        });
        try
        {
            vm.InputText = "Ship the macOS build with the new picker.";
            _ = vm.SendPromptAsync();
            Frames.Until(() => vm.Timeline.OfType<PermissionCardItem>().Any(), milliseconds: 8000);
            Save(window, "approval");
        }
        finally
        {
            window.Close();
            Dispatcher.UIThread.RunJobs();
        }
    }

    /// <summary>A split workbench: agent conversation on the left, a terminal running a release build on the right.</summary>
    [AvaloniaFact]
    public async Task Split()
    {
        if (string.IsNullOrEmpty(Output)) return;
        AppHost.Get<FakeTerminalConnectionFactory>().StartOverride = (_, columns, rows) => new ScriptedTerminal(BuildTranscript(columns));
        var (window, vm) = OpenWorkbench();
        try
        {
            vm.InputText = "Switch the model picker to rebind the live session instead of restarting it.";
            await vm.SendPromptAsync();
            Frames.Until(() => vm.Timeline.OfType<AssistantTurnItem>().Any(t => !t.IsStreaming && t.MarkdownText.Length > 0),
                milliseconds: 8000);
            // The agent is alone in its group, so splitting right starts a terminal there: agent left, shell right.
            AppHost.Get<ShellViewModel>().Workspace.SplitRight();
            Frames.Until(() => AppHost.Get<FakeTerminalConnectionFactory>().Started.Count > 0, milliseconds: 3000);
            Save(window, "split");
        }
        finally
        {
            window.Close();
            Dispatcher.UIThread.RunJobs();
        }
    }

    /// <summary>A build log sized to the pane, dimmed the way a real shell prints it.</summary>
    private static string BuildTranscript(int columns)
    {
        var wide = columns >= 100;
        return
            $"\u001b[38;5;245m~/code/Octopus/Octopus\u001b[0m  \u001b[38;5;205mmain\u001b[0m\n" +
            "\u001b[38;5;114m❯\u001b[0m \u001b[1mdotnet build Octopus.slnx -c Release\u001b[0m\n" +
            "  Determining projects to restore...\n" +
            "  All projects are up-to-date for restore.\n" +
            "\u001b[38;5;245m  Octopus.Core -> bin/Release/net11.0/Octopus.Core.dll\u001b[0m\n" +
            "\u001b[38;5;245m  Octopus.Storage -> bin/Release/net11.0/Octopus.Storage.dll\u001b[0m\n" +
            "\u001b[38;5;245m  Octopus.Agents -> bin/Release/net11.0/Octopus.Agents.dll\u001b[0m\n" +
            "\u001b[38;5;245m  Octopus.Acp -> bin/Release/net11.0/Octopus.Acp.dll\u001b[0m\n" +
            "\u001b[38;5;245m  Octopus.Terminal -> bin/Release/net11.0/Octopus.Terminal.dll\u001b[0m\n" +
            "\u001b[38;5;245m  Octopus.Runtime -> bin/Release/net11.0/Octopus.Runtime.dll\u001b[0m\n" +
            "\u001b[38;5;245m  Octopus -> bin/Release/net11.0/Octopus.dll\u001b[0m\n" +
            "\n" +
            "\u001b[38;5;114mBuild succeeded.\u001b[0m\n" +
            (wide ? "\u001b[38;5;245m    0 Warning(s)    0 Error(s)\u001b[0m\n" : "\u001b[38;5;245m    0 Warning(s)\u001b[0m\n") +
            "\u001b[38;5;245mTime Elapsed 00:00:04.13\u001b[0m\n" +
            "\n" +
            "\u001b[38;5;114m❯\u001b[0m \u001b[7m \u001b[0m";
    }

    /// <summary>A pty that prints one scripted transcript and then waits, like an idle shell.</summary>
    private sealed class ScriptedTerminal(string transcript) : ITerminalConnection
    {
        private readonly TaskCompletionSource<TerminalExit> _exit = new();

        public int ProcessId => 4242;

        public async IAsyncEnumerable<ReadOnlyMemory<byte>> ReadOutputAsync(
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            foreach (var chunk in transcript.Split('\n'))
            {
                // A pty needs CR before LF: LF alone moves down but keeps the column, so every line would drift right.
                yield return System.Text.Encoding.UTF8.GetBytes(chunk.TrimEnd('\r') + "\r\n");
                await Task.Delay(12, cancellationToken).ConfigureAwait(false);
            }
            await Task.WhenAny(Task.Delay(Timeout.Infinite, cancellationToken), _exit.Task).ConfigureAwait(false);
        }

        public ValueTask WriteAsync(ReadOnlyMemory<byte> input, CancellationToken cancellationToken = default) =>
            ValueTask.CompletedTask;

        public ValueTask ResizeAsync(int columns, int rows, int pixelWidth, int pixelHeight) => ValueTask.CompletedTask;

        public ValueTask SignalAsync(TerminalSignal signal)
        {
            _exit.TrySetResult(new TerminalExit(0, null));
            return ValueTask.CompletedTask;
        }

        public ValueTask<string?> GetForegroundProcessNameAsync() => ValueTask.FromResult<string?>(null);

        public Task<TerminalExit> Exited => _exit.Task;

        public ValueTask DisposeAsync()
        {
            _exit.TrySetResult(new TerminalExit(0, null));
            return ValueTask.CompletedTask;
        }
    }
}
