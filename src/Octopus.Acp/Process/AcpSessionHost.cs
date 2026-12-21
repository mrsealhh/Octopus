using System.Diagnostics;
using System.Text;
using Octopus.Acp.Client;
using Octopus.Acp.Dialects;
using Octopus.Acp.Protocol;
using Octopus.Acp.Transport;
using Octopus.Core.Agents;
using Octopus.Platform;

namespace Octopus.Acp.Process;

/// <summary>Live ACP session abstraction consumed by the GUI tab (mockable in headless tests).</summary>
public interface IAcpSession : IAsyncDisposable
{
    private static readonly Task NeverExitedTask = new TaskCompletionSource().Task;

    event Action<AcpRuntimeEvent>? EventReceived;
    bool IsConnected { get; }
    /// <summary>
    /// Completes when an active started session exits/closes or when the session is disposed.
    /// Auth-pending runtime replacement does not complete it, independently of whether stdout/stderr has drained.
    /// </summary>
    Task ProcessExited => NeverExitedTask;
    string? SessionId { get; }
    AcpInitializeResult? Initialized { get; }
    AcpSessionModeState? Modes { get; }
    IReadOnlyList<AcpSessionConfigOption> ConfigOptions { get; }
    AcpSessionModelState? Models { get; }
    IReadOnlyList<AcpAvailableCommand> AvailableCommands { get; }
    IReadOnlyList<AcpMcpAttachmentStatus> McpAttachments => [];
    IAcpDialect Dialect { get; }
    string SourceLabel { get; }
    string GetStderrSnapshot();

    Task<AcpSessionStartResult> StartAsync(
        string workingDirectory,
        IReadOnlyList<string>? additionalDirectories = null,
        string? resumeSessionId = null,
        CancellationToken cancellationToken = default);
    Task<AcpPromptResult> PromptAsync(
        string text,
        IReadOnlyList<AcpPromptAttachment>? attachments = null,
        CancellationToken cancellationToken = default);
    /// <summary>
    /// Prompt variant whose <paramref name="onPromptWritten"/> fires after the session/prompt request line has been
    /// written to the agent transport. The default falls back to a plain prompt and never invokes the callback;
    /// callers must treat a missing callback as an unsupported submission signal rather than assuming acceptance.
    /// </summary>
    Task<AcpPromptResult> PromptWithSubmissionCallbackAsync(
        string text,
        IReadOnlyList<AcpPromptAttachment>? attachments,
        Action? onPromptWritten,
        CancellationToken cancellationToken = default) =>
        PromptAsync(text, attachments, cancellationToken);
    Task CancelAsync();
    Task SetModeAsync(string modeId, CancellationToken cancellationToken = default);
    Task SetModelAsync(string modelId, CancellationToken cancellationToken = default);
    Task SetConfigOptionAsync(string configId, string value, CancellationToken cancellationToken = default);
    Task SetBooleanConfigOptionAsync(string configId, bool value, CancellationToken cancellationToken = default);

    Task AuthenticateAsync(string methodId, IReadOnlyDictionary<string, string>? meta = null, CancellationToken cancellationToken = default) =>
        Task.CompletedTask;
    Task LogoutAsync(CancellationToken cancellationToken = default) =>
        Task.CompletedTask;
    Task<AcpSessionListResult> ListSessionsAsync(string? workingDirectory = null, string? cursor = null, CancellationToken cancellationToken = default) =>
        Task.FromResult(new AcpSessionListResult());
    Task<AcpSessionStartResult> ForkSessionAsync(string? workingDirectory = null, string? cursorId = null, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("ACP session/fork is not supported by this session.");
    /// <summary>
    /// Forks the saved session <paramref name="sourceSessionId"/> in a short-lived second agent process that starts
    /// with this session's launch environment changed by <paramref name="environmentOverrides"/> (a null value unsets
    /// the variable). For an agent that reads the transcript to copy from its own environment while a wrapper
    /// launcher put the transcript elsewhere, which this process cannot be pointed at once it runs.
    /// </summary>
    Task<AcpSessionStartResult> ForkSessionInSeparateProcessAsync(
        string sourceSessionId,
        string workingDirectory,
        IReadOnlyDictionary<string, string?> environmentOverrides,
        CancellationToken cancellationToken = default) =>
        ForkSessionInSeparateProcessAsync(sourceSessionId, workingDirectory, environmentOverrides, cursorId: null, cancellationToken);

    Task<AcpSessionStartResult> ForkSessionInSeparateProcessAsync(
        string sourceSessionId,
        string workingDirectory,
        IReadOnlyDictionary<string, string?> environmentOverrides,
        string? cursorId,
        CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("Forking in a separate process is not supported by this session.");
    Task CloseSessionAsync(CancellationToken cancellationToken = default) =>
        Task.CompletedTask;
    Task DeleteSessionAsync(string sessionId, CancellationToken cancellationToken = default) =>
        Task.CompletedTask;
    Task ArchiveSessionAsync(CancellationToken cancellationToken = default) =>
        Task.CompletedTask;
    AcpTerminalSnapshot? TryGetTerminalSnapshot(string terminalId) => null;
}

/// <summary>Creates a live <see cref="IAcpSession"/> for a resolved launch plan.</summary>
public interface IAcpSessionFactory
{
    IAcpSession Create(AcpLaunchPlan plan, AcpSessionCallbacks callbacks);
}

public sealed class AcpSessionCallbacks
{
    public int PreferredProtocolVersion { get; init; } = AcpProtocolConstants.DefaultPreferredProtocolVersion;
    public bool EnableFormElicitation { get; init; } = true;
    public bool EnableUrlElicitation { get; init; } = true;
    public bool EnablePromptSuggestions { get; init; } = true;
    public bool EnableClientFileSystem { get; init; }
    public bool EnableClientTerminal { get; init; }
    public bool EnableTerminalAuth { get; init; } = true;
    public bool EnableWireLogging { get; init; }
    public Action<string>? OnWireLog { get; init; }
    public IReadOnlyList<AcpMcpServerConfig> McpServers { get; init; } = [];
    public IReadOnlyList<string>? AllowedFileSystemRoots { get; init; }
    public Func<string, string?>? TryReadUnsavedBuffer { get; init; }
    public Action<string, string>? OnFileWritten { get; init; }
    public Func<string>? GetActivePermissionMode { get; init; }
    /// <summary>Predicate marking first-party tool calls (the host's own MCP servers) approved without involving the user.</summary>
    public Func<AcpToolCallUpdate, bool>? AutoApproveToolCall { get; init; }
    public Func<AcpPermissionRequest, CancellationToken, Task<string?>>? OnPermissionRequest { get; init; }
    public Func<AcpQuestionRequest, CancellationToken, Task<IReadOnlyDictionary<string, IReadOnlyList<string>>?>>? OnQuestionRequest { get; init; }
    public Func<AcpQuestionRequest, CancellationToken, Task<AcpFormElicitationResponse>>? OnFormElicitationRequest { get; init; }
    public Func<AcpUrlElicitationRequest, CancellationToken, Task<AcpElicitationAction>>? OnUrlElicitationRequest { get; init; }
    internal TimeSpan? StartupCloseObservationWindowOverride { get; init; }
}

/// <summary>Production factory spawning local stdio ACP subprocesses or remote WebSocket / Streamable HTTP ACP sessions.</summary>
public sealed class AcpProcessSessionFactory(AcpDialectRegistry dialects, IExecutableLocator? locator = null) : IAcpSessionFactory
{
    public IAcpSession Create(AcpLaunchPlan plan, AcpSessionCallbacks callbacks)
    {
        var dialect = dialects.Resolve(plan.DialectId);
        if (AcpLaunchResolver.IsRemoteTransport(plan.Transport))
        {
            return new AcpRemoteSession(plan, dialect, callbacks);
        }
        return new AcpProcessSession(plan, dialect, callbacks, locator);
    }
}

/// <summary>Owns a child ACP OS process, captures its stderr ring buffer, and drives <see cref="AcpSessionRuntime"/>.</summary>
public sealed class AcpProcessSession : IAcpSession
{
    private const int MaxStderrChars = 64 * 1024;

    private readonly AcpLaunchPlan _plan;
    private readonly IAcpDialect _dialect;
    private readonly AcpSessionCallbacks _callbacks;
    private readonly IExecutableLocator? _locator;
    private readonly StringBuilder _stderr = new();
    private readonly StringBuilder _diagnostics = new();
    private readonly object _stderrGate = new();
    private readonly TaskCompletionSource _processExited = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private static readonly TimeSpan StartupCloseObservationWindow = TimeSpan.FromMilliseconds(30);
    private (AcpSessionRuntime Runtime, Exception Reason)? _runtimeCloseReasonDuringStart;
    private OwnedProcess? _process;
    private Action? _processExitedHandler;
    private AcpSessionRuntime? _runtime;
    private AcpTerminalHandler? _terminalHandler;
    private enum SessionLifecycleState
    {
        Idle,
        Starting,
        AuthPending,
        Started,
        Disposed,
    }

    private SessionLifecycleState _lifecycleState = SessionLifecycleState.Idle;
    private Action<AcpRuntimeEvent>? _runtimeEventHandler;
    private Task? _disposeTask;
    private Task? _pendingRestartCleanupTask;
    // Hands a process started on the thread pool over to this session, or to nothing when it was disposed meanwhile.
    private readonly Lock _processGate = new();

    public AcpProcessSession(
        AcpLaunchPlan plan,
        IAcpDialect dialect,
        AcpSessionCallbacks callbacks,
        IExecutableLocator? locator = null)
    {
        _plan = plan;
        _dialect = dialect;
        _callbacks = callbacks;
        _locator = locator;
    }

    public event Action<AcpRuntimeEvent>? EventReceived;

    public bool IsConnected
    {
        get
        {
            lock (_processGate)
            {
                return _lifecycleState == SessionLifecycleState.Started
                    && _runtime is { IsClosed: false }
                    && _process is { HasExited: false };
            }
        }
    }
    public Task ProcessExited => _processExited.Task;
    public string? SessionId => _runtime?.SessionId;
    public AcpInitializeResult? Initialized => _runtime?.Initialized;
    public AcpSessionModeState? Modes => _runtime?.Modes;
    public IReadOnlyList<AcpSessionConfigOption> ConfigOptions => _runtime?.ConfigOptions ?? [];
    public AcpSessionModelState? Models => _runtime?.Models;
    public IReadOnlyList<AcpAvailableCommand> AvailableCommands => _runtime?.AvailableCommands ?? [];
    public IReadOnlyList<AcpMcpAttachmentStatus> McpAttachments => _runtime?.McpAttachments ?? [];
    public IAcpDialect Dialect => _dialect;
    public string SourceLabel => _plan.SourceLabel;

    public string GetStderrSnapshot()
    {
        lock (_stderrGate)
        {
            if (_diagnostics.Length == 0) return _stderr.ToString();
            if (_stderr.Length == 0) return _diagnostics.ToString();
            return $"{_stderr}\n--- ACP Diagnostics ---\n{_diagnostics}";
        }
    }

    private string GetProcessStderrOnly()
    {
        lock (_stderrGate)
        {
            return _stderr.ToString();
        }
    }

    private void AppendDiagnostic(string message)
    {
        if (string.IsNullOrWhiteSpace(message)) return;
        message = AcpSignInUrlRedactor.Redact(message);
        lock (_stderrGate)
        {
            if (_diagnostics.Length > 0) _diagnostics.Append('\n');
            _diagnostics.Append(message);
            if (_diagnostics.Length > MaxStderrChars)
            {
                _diagnostics.Remove(0, _diagnostics.Length - MaxStderrChars);
            }
        }
    }

    public AcpTerminalSnapshot? TryGetTerminalSnapshot(string terminalId) =>
        _terminalHandler?.TryGetSnapshot(terminalId);

    public async Task<AcpSessionStartResult> StartAsync(
        string workingDirectory,
        IReadOnlyList<string>? additionalDirectories = null,
        string? resumeSessionId = null,
        CancellationToken cancellationToken = default)
    {
        AcpSessionRuntime? retained = null;
        OwnedProcess? retainedProcess = null;
        var retainedDied = false;
        lock (_processGate)
        {
            ObjectDisposedException.ThrowIf(_lifecycleState == SessionLifecycleState.Disposed, this);
            if (_lifecycleState is SessionLifecycleState.Starting or SessionLifecycleState.Started)
            {
                throw new InvalidOperationException("ACP session is already started or starting.");
            }
            if (_lifecycleState == SessionLifecycleState.AuthPending && _runtime is { } existing)
            {
                if (!existing.IsClosingOrClosed && _process is { HasExited: false })
                {
                    retained = existing;
                    retainedProcess = _process;
                }
                else
                {
                    retainedDied = true;
                }
            }
            _lifecycleState = SessionLifecycleState.Starting;
            _runtimeCloseReasonDuringStart = null;
        }

        if (retained is not null)
        {
            AcpSessionStartResult retainedStarted;
            try
            {
                retainedStarted = await retained.StartSessionAsync(workingDirectory, additionalDirectories, resumeSessionId, cancellationToken).ConfigureAwait(false);
            }
            catch (AcpAuthRequiredException)
            {
                lock (_processGate) { if (_lifecycleState != SessionLifecycleState.Disposed) _lifecycleState = SessionLifecycleState.AuthPending; }
                throw;
            }
            catch
            {
                await DisposeAsync().ConfigureAwait(false);
                throw;
            }

            AcpConnectionClosedException? retainedStartupClose;
            try
            {
                retainedStartupClose = await CompleteStartupOrGetCloseErrorAsync(retained, retainedProcess, cancellationToken).ConfigureAwait(false);
            }
            catch
            {
                await DisposeAsync().ConfigureAwait(false);
                throw;
            }
            if (retainedStartupClose is not null)
            {
                await DisposeAsync().ConfigureAwait(false);
                throw retainedStartupClose;
            }
            return retainedStarted;
        }
        if (retainedDied)
        {
            await TrackRestartCleanupAsync(CleanupRetainedResourcesForRestartAsync).ConfigureAwait(false);
            lock (_processGate)
            {
                ObjectDisposedException.ThrowIf(_lifecycleState != SessionLifecycleState.Starting, this);
            }
        }

        (OwnedProcess Process, Action OnExited, string WorkingDirectory) start;
        try
        {
            start = await Task.Run(() =>
            {
                lock (_processGate)
                {
                    ObjectDisposedException.ThrowIf(_lifecycleState != SessionLifecycleState.Starting, this);
                }
                return StartProcess(workingDirectory);
            }, cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            lock (_processGate)
            {
                if (_lifecycleState == SessionLifecycleState.Starting) _lifecycleState = SessionLifecycleState.Idle;
            }
            throw;
        }
        var (proc, onExited, effectiveCwd) = start;
        var stderrTask = Task.Run(() => PumpStderrAsync(proc.StandardError));
        var resolvedMcpServers = AcpMcpCommandResolver.Resolve(
            _callbacks.McpServers,
            _locator,
            _plan.Environment,
            effectiveCwd,
            AppendDiagnostic);
        AcpSessionRuntime? runtime = null;
        var adopted = false;
        lock (_processGate)
        {
            if (_lifecycleState == SessionLifecycleState.Starting)
            {
                AcpFileSystemHandler? fsHandler = null;
                if (_callbacks.EnableClientFileSystem)
                {
                    fsHandler = new AcpFileSystemHandler(
                        _callbacks.AllowedFileSystemRoots,
                        _callbacks.TryReadUnsavedBuffer,
                        _callbacks.OnFileWritten);
                }
                if (_callbacks.EnableClientTerminal)
                {
                    _terminalHandler = new AcpTerminalHandler(effectiveCwd, _plan.Environment);
                }

                runtime = new AcpSessionRuntime(
                    proc.StandardOutput,
                    proc.StandardInput,
                    new AcpSessionRuntimeOptions
                    {
                        Dialect = _dialect,
                        PermissionStrategy = _plan.PermissionStrategy,
                        PreferredProtocolVersion = _callbacks.PreferredProtocolVersion,
                        EnableFormElicitation = _callbacks.EnableFormElicitation,
                        EnableUrlElicitation = _callbacks.EnableUrlElicitation,
                        EnablePromptSuggestions = _callbacks.EnablePromptSuggestions,
                        EnableClientFileSystem = _callbacks.EnableClientFileSystem,
                        EnableClientTerminal = _callbacks.EnableClientTerminal,
                        EnableTerminalAuth = _callbacks.EnableTerminalAuth,
                        EnableWireLogging = _callbacks.EnableWireLogging,
                        OnWireLog = _callbacks.OnWireLog,
                        AgentVersion = _plan.AgentVersion,
                        InitializeTimeout = _plan.InitializeTimeout ?? TimeSpan.FromSeconds(60),
                        DescribeEofCloseAsync = ct => DescribeProcessExitAsync(proc, ct),
                        Environment = _plan.Environment,
                        McpServers = resolvedMcpServers,
                        FileSystemHandler = fsHandler,
                        TerminalHandler = _terminalHandler,
                        GetActivePermissionMode = _callbacks.GetActivePermissionMode,
                        AutoApproveToolCall = _callbacks.AutoApproveToolCall,
                        OnPermissionRequest = _callbacks.OnPermissionRequest,
                        OnQuestionRequest = _callbacks.OnQuestionRequest,
                        OnFormElicitationRequest = _callbacks.OnFormElicitationRequest,
                        OnUrlElicitationRequest = _callbacks.OnUrlElicitationRequest,
                    });
                void OnRuntimeEvent(AcpRuntimeEvent evt)
                {
                    var disposeOnClose = false;
                    bool isCurrent;
                    lock (_processGate)
                    {
                        isCurrent = ReferenceEquals(_runtime, runtime) && _lifecycleState != SessionLifecycleState.Disposed;
                        if (isCurrent && evt is AcpClosedEvent closed)
                        {
                            if (_lifecycleState == SessionLifecycleState.Starting)
                            {
                                _runtimeCloseReasonDuringStart = (runtime, closed.Reason);
                            }
                            disposeOnClose = _lifecycleState == SessionLifecycleState.Started;
                        }
                    }
                    if (!isCurrent) return;
                    if (evt is AcpDiagnosticEvent diag) AppendDiagnostic(diag.Message);
                    try
                    {
                        EventReceived?.Invoke(evt);
                    }
                    finally
                    {
                        if (disposeOnClose)
                        {
                            _ = Task.Run(async () =>
                            {
                                try { await DisposeAsync().ConfigureAwait(false); } catch { }
                            });
                        }
                    }
                }
                runtime.EventReceived += OnRuntimeEvent;
                _runtimeEventHandler = OnRuntimeEvent;
                _processExitedHandler = onExited;
                _process = proc;
                _runtime = runtime;
                adopted = true;
            }
        }
        if (!adopted || runtime is null)
        {
            try { proc.Exited -= onExited; } catch { }
            try { await proc.TerminateGroupAsync(TimeSpan.FromMilliseconds(100), CancellationToken.None).ConfigureAwait(false); } catch { }
            proc.Dispose();
            throw new ObjectDisposedException(GetType().FullName);
        }
        if (SafeHasExited(proc))
        {
            ScheduleLeaderExitDrain(proc, TimeSpan.FromMilliseconds(300));
        }

        runtime.Start();
        AcpSessionStartResult started;
        try
        {
            started = await runtime.StartSessionAsync(workingDirectory, additionalDirectories, resumeSessionId, cancellationToken).ConfigureAwait(false);
        }
        catch (AcpAuthRequiredException)
        {
            lock (_processGate) { if (_lifecycleState != SessionLifecycleState.Disposed) _lifecycleState = SessionLifecycleState.AuthPending; }
            throw;
        }
        catch (Exception ex)
        {
            await DisposeAsync().ConfigureAwait(false);
            try { await stderrTask.WaitAsync(TimeSpan.FromSeconds(1)).ConfigureAwait(false); } catch { }
            var stderr = GetProcessStderrOnly().Trim();
            if (!string.IsNullOrWhiteSpace(stderr) && !ex.Message.Contains(stderr, StringComparison.Ordinal))
            {
                var tail = string.Join("\n", stderr.Replace("\r\n", "\n").Split('\n', StringSplitOptions.RemoveEmptyEntries).TakeLast(6));
                throw new AcpException($"{ex.Message}\n{tail}", ex);
            }
            throw;
        }

        AcpConnectionClosedException? startupClose;
        try
        {
            startupClose = await CompleteStartupOrGetCloseErrorAsync(runtime, proc, cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            await DisposeAsync().ConfigureAwait(false);
            throw;
        }
        if (startupClose is not null)
        {
            await DisposeAsync().ConfigureAwait(false);
            throw startupClose;
        }
        return started;
    }

    private async Task<AcpConnectionClosedException?> CompleteStartupOrGetCloseErrorAsync(
        AcpSessionRuntime runtime,
        OwnedProcess? proc,
        CancellationToken cancellationToken)
    {
        var window = _callbacks.StartupCloseObservationWindowOverride ?? StartupCloseObservationWindow;
        await Task.Delay(window, cancellationToken).ConfigureAwait(false);
        await WaitForObservedStartupCloseAsync(runtime, cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        lock (_processGate)
        {
            if (_lifecycleState == SessionLifecycleState.Disposed)
            {
                return new AcpConnectionClosedException("ACP session was disposed during startup.");
            }
            if (!ReferenceEquals(_runtime, runtime))
            {
                return new AcpConnectionClosedException("ACP session runtime was replaced during startup.");
            }
            if (_runtimeCloseReasonDuringStart is { } closeDuringStart
                && ReferenceEquals(closeDuringStart.Runtime, runtime))
            {
                return closeDuringStart.Reason as AcpConnectionClosedException
                    ?? new AcpConnectionClosedException($"ACP transport closed during session startup: {closeDuringStart.Reason.Message}", closeDuringStart.Reason);
            }
            if (runtime.IsClosingOrClosed)
            {
                return runtime.ClosedError as AcpConnectionClosedException
                    ?? new AcpConnectionClosedException(
                        runtime.ClosedError is null
                            ? "ACP transport closed during session startup."
                            : $"ACP transport closed during session startup: {runtime.ClosedError.Message}",
                        runtime.ClosedError);
            }
            if (proc is null || SafeHasExited(proc))
            {
                return new AcpConnectionClosedException("ACP process exited during session startup.");
            }
            _lifecycleState = SessionLifecycleState.Started;
            return null;
        }
    }

    private static async Task WaitForObservedStartupCloseAsync(AcpSessionRuntime runtime, CancellationToken cancellationToken)
    {
        if (!runtime.IsClosingOrClosed || runtime.IsClosed) return;
        using var timeout = new CancellationTokenSource(TimeSpan.FromMilliseconds(300));
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token, cancellationToken);
        try
        {
            while (!runtime.IsClosed)
            {
                await Task.Delay(2, linked.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
        }
    }

    private async Task TrackRestartCleanupAsync(Func<Task> cleanupFactory)
    {
        Task cleanup;
        lock (_processGate)
        {
            cleanup = cleanupFactory();
            _pendingRestartCleanupTask = cleanup;
        }
        try
        {
            await cleanup.ConfigureAwait(false);
        }
        finally
        {
            lock (_processGate)
            {
                if (ReferenceEquals(_pendingRestartCleanupTask, cleanup)) _pendingRestartCleanupTask = null;
            }
        }
    }

    private async Task CleanupRetainedResourcesForRestartAsync()
    {
        OwnedProcess? proc;
        AcpSessionRuntime? runtime;
        AcpTerminalHandler? terminal;
        Action? exitedHandler;
        Action<AcpRuntimeEvent>? runtimeEventHandler;
        lock (_processGate)
        {
            proc = _process;
            runtime = _runtime;
            terminal = _terminalHandler;
            exitedHandler = _processExitedHandler;
            runtimeEventHandler = _runtimeEventHandler;
            _process = null;
            _runtime = null;
            _terminalHandler = null;
            _processExitedHandler = null;
            _runtimeEventHandler = null;
        }
        if (runtime is not null)
        {
            if (runtimeEventHandler is not null)
            {
                try { runtime.EventReceived -= runtimeEventHandler; } catch { }
            }
            try { await runtime.DisposeAsync().ConfigureAwait(false); } catch { }
        }
        if (proc is not null)
        {
            if (exitedHandler is not null)
            {
                try { proc.Exited -= exitedHandler; } catch { }
            }
            try { await proc.TerminateGroupAsync(TimeSpan.FromMilliseconds(150), CancellationToken.None).ConfigureAwait(false); } catch { }
            proc.Dispose();
        }
        if (terminal is not null)
        {
            try { await terminal.DisposeAsync().ConfigureAwait(false); } catch { }
        }
    }

    private void ScheduleLeaderExitDrain(OwnedProcess proc, TimeSpan delay)
    {
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(delay).ConfigureAwait(false);
                bool shouldTerminate;
                lock (_processGate)
                {
                    shouldTerminate = ReferenceEquals(_process, proc) && _lifecycleState != SessionLifecycleState.Disposed;
                }
                if (shouldTerminate)
                {
                    await proc.TerminateGroupAsync(TimeSpan.FromMilliseconds(100), CancellationToken.None).ConfigureAwait(false);
                }
            }
            catch { }
        });
    }

    private (OwnedProcess Process, Action OnExited, string WorkingDirectory) StartProcess(string workingDirectory)
    {
        var effectiveCwd = Directory.Exists(workingDirectory) ? workingDirectory : _plan.WorkingDirectory;
        var psi = new ProcessStartInfo
        {
            FileName = _plan.Executable,
            WorkingDirectory = effectiveCwd,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (var arg in _plan.Arguments)
        {
            psi.ArgumentList.Add(arg);
        }
        psi.Environment.Clear();
        foreach (var (k, v) in _plan.Environment)
        {
            psi.Environment[k] = v;
        }
        foreach (var unset in _plan.UnsetEnvironment)
        {
            psi.Environment.Remove(unset);
        }

        var proc = OwnedProcess.Start(psi);
        Action onExited = () =>
        {
            bool isStarted;
            lock (_processGate)
            {
                isStarted = ReferenceEquals(_process, proc) && _lifecycleState == SessionLifecycleState.Started;
                if (isStarted)
                {
                    _processExited.TrySetResult();
                }
            }
            // Started sessions may drain trailing stdout from a short-lived child after leader exit while credentials
            // are revoked on ProcessExited; Starting/AuthPending exits reap descendants promptly.
            ScheduleLeaderExitDrain(proc, isStarted ? TimeSpan.FromSeconds(10) : TimeSpan.FromMilliseconds(300));
        };
        proc.Exited += onExited;
        return (proc, onExited, effectiveCwd);
    }

    public Task<AcpPromptResult> PromptAsync(
        string text,
        IReadOnlyList<AcpPromptAttachment>? attachments = null,
        CancellationToken cancellationToken = default) =>
        RequireRuntime().PromptAsync(text, attachments, cancellationToken);

    public Task<AcpPromptResult> PromptWithSubmissionCallbackAsync(
        string text,
        IReadOnlyList<AcpPromptAttachment>? attachments,
        Action? onPromptWritten,
        CancellationToken cancellationToken = default) =>
        RequireRuntime().PromptAsync(text, attachments, cancellationToken, onPromptWritten);

    public Task CancelAsync() => _runtime?.CancelAsync() ?? Task.CompletedTask;

    public Task SetModeAsync(string modeId, CancellationToken cancellationToken = default) =>
        RequireRuntime().SetModeAsync(modeId, cancellationToken);

    public Task SetModelAsync(string modelId, CancellationToken cancellationToken = default) =>
        RequireRuntime().SetModelAsync(modelId, cancellationToken);

    public Task SetConfigOptionAsync(string configId, string value, CancellationToken cancellationToken = default) =>
        RequireRuntime().SetConfigOptionAsync(configId, value, cancellationToken);

    public Task SetBooleanConfigOptionAsync(string configId, bool value, CancellationToken cancellationToken = default) =>
        RequireRuntime().SetBooleanConfigOptionAsync(configId, value, cancellationToken);

    public Task AuthenticateAsync(string methodId, IReadOnlyDictionary<string, string>? meta = null, CancellationToken cancellationToken = default) =>
        RequireRuntime().AuthenticateAsync(methodId, meta, cancellationToken);

    public Task LogoutAsync(CancellationToken cancellationToken = default) =>
        RequireRuntime().LogoutAsync(cancellationToken);

    public Task<AcpSessionListResult> ListSessionsAsync(string? workingDirectory = null, string? cursor = null, CancellationToken cancellationToken = default) =>
        RequireRuntime().ListSessionsAsync(workingDirectory, cursor, cancellationToken);

    public Task<AcpSessionStartResult> ForkSessionAsync(string? workingDirectory = null, string? cursorId = null, CancellationToken cancellationToken = default) =>
        RequireRuntime().ForkSessionAsync(sessionId: null, workingDirectory: workingDirectory, cursorId: cursorId, cancellationToken: cancellationToken);

    public Task<AcpSessionStartResult> ForkSessionInSeparateProcessAsync(
        string sourceSessionId,
        string workingDirectory,
        IReadOnlyDictionary<string, string?> environmentOverrides,
        CancellationToken cancellationToken = default) =>
        ForkSessionInSeparateProcessAsync(sourceSessionId, workingDirectory, environmentOverrides, cursorId: null, cancellationToken);

    public async Task<AcpSessionStartResult> ForkSessionInSeparateProcessAsync(
        string sourceSessionId,
        string workingDirectory,
        IReadOnlyDictionary<string, string?> environmentOverrides,
        string? cursorId,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sourceSessionId);
        var environment = new Dictionary<string, string>(_plan.Environment);
        var unset = new List<string>(_plan.UnsetEnvironment);
        foreach (var (name, value) in environmentOverrides)
        {
            unset.RemoveAll(u => string.Equals(u, name, StringComparison.Ordinal));
            if (value is null)
            {
                environment.Remove(name);
                unset.Add(name);
            }
            else
            {
                environment[name] = value;
            }
        }

        // Only the fork runs here: no MCP servers, client tools, or prompts to the user.
        var callbacks = new AcpSessionCallbacks
        {
            PreferredProtocolVersion = _callbacks.PreferredProtocolVersion,
            EnableFormElicitation = false,
            EnableUrlElicitation = false,
            EnablePromptSuggestions = false,
            EnableTerminalAuth = false,
            GetActivePermissionMode = _callbacks.GetActivePermissionMode,
        };
        await using var helper = new AcpProcessSession(_plan with { Environment = environment, UnsetEnvironment = unset }, _dialect, callbacks, _locator);
        await helper.StartAsync(workingDirectory, cancellationToken: cancellationToken).ConfigureAwait(false);
        return await helper.RequireRuntime()
            .ForkSessionAsync(sessionId: sourceSessionId, workingDirectory: workingDirectory, cursorId: cursorId, cancellationToken: cancellationToken)
            .ConfigureAwait(false);
    }

    public Task CloseSessionAsync(CancellationToken cancellationToken = default) =>
        _runtime?.CloseSessionAsync(cancellationToken: cancellationToken) ?? Task.CompletedTask;

    public Task DeleteSessionAsync(string sessionId, CancellationToken cancellationToken = default) =>
        RequireRuntime().DeleteSessionAsync(sessionId, cancellationToken);

    public Task ArchiveSessionAsync(CancellationToken cancellationToken = default) =>
        RequireRuntime().ArchiveSessionAsync(cancellationToken: cancellationToken);

    public ValueTask DisposeAsync()
    {
        return new ValueTask(EnsureDisposeTask());
    }

    private Task EnsureDisposeTask()
    {
        TaskCompletionSource? completion = null;
        Task task;
        lock (_processGate)
        {
            if (_disposeTask is not null) return _disposeTask;
            _lifecycleState = SessionLifecycleState.Disposed;
            completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _disposeTask = completion.Task;
            task = completion.Task;
        }
        _ = Task.Run(async () =>
        {
            try { await DisposeCoreAsync().ConfigureAwait(false); }
            catch { }
            completion.TrySetResult();
        });
        return task;
    }

    private async Task DisposeCoreAsync()
    {
        try
        {
            Task? pendingRestartCleanup;
            OwnedProcess? proc;
            AcpSessionRuntime? rt;
            AcpTerminalHandler? termHandler;
            Action? exitedHandler;
            Action<AcpRuntimeEvent>? runtimeEventHandler;
            lock (_processGate)
            {
                pendingRestartCleanup = _pendingRestartCleanupTask;
                proc = _process;
                rt = _runtime;
                termHandler = _terminalHandler;
                exitedHandler = _processExitedHandler;
                runtimeEventHandler = _runtimeEventHandler;
                _process = null;
                _runtime = null;
                _terminalHandler = null;
                _processExitedHandler = null;
                _runtimeEventHandler = null;
            }
            if (pendingRestartCleanup is not null)
            {
                try { await pendingRestartCleanup.ConfigureAwait(false); } catch { }
            }
            if (rt is not null && runtimeEventHandler is not null)
            {
                try { rt.EventReceived -= runtimeEventHandler; } catch { }
            }

            if (rt is not null)
            {
                try { await rt.CancelAsync().ConfigureAwait(false); } catch { }
                try
                {
                    using var closeCts = new CancellationTokenSource(TimeSpan.FromMilliseconds(600));
                    await rt.CloseSessionAsync(cancellationToken: closeCts.Token).ConfigureAwait(false);
                }
                catch { }
                rt.DrainNotifications();
            }

            // Terminate the child process tree and any client-hosted terminals BEFORE disposing the JSON-RPC peer,
            // so stdout hits EOF immediately and AcpJsonRpcPeer.DisposeAsync never blocks waiting on an active pipe read.
            var terminalDisposeTask = termHandler is not null
                ? DisposeTerminalHandlerAsync(termHandler)
                : Task.CompletedTask;

            if (proc is not null)
            {
                try { proc.CloseStandardInput(); } catch { }
                try
                {
                    if (!proc.HasExited)
                    {
                        using var graceCts = new CancellationTokenSource(TimeSpan.FromMilliseconds(400));
                        try { await proc.WaitForExitAsync(graceCts.Token).ConfigureAwait(false); }
                        catch (OperationCanceledException) { }
                    }
                    await proc.TerminateGroupAsync(TimeSpan.FromMilliseconds(300), CancellationToken.None).ConfigureAwait(false);
                }
                catch { }
            }

            await terminalDisposeTask.ConfigureAwait(false);

            if (rt is not null)
            {
                try { await rt.DisposeAsync().ConfigureAwait(false); } catch { }
            }

            if (proc is not null)
            {
                if (exitedHandler is not null)
                {
                    try { proc.Exited -= exitedHandler; } catch { }
                }
                try { proc.Dispose(); } catch { }
            }
        }
        finally
        {
            _processExited.TrySetResult();
        }
    }

    private static async Task DisposeTerminalHandlerAsync(AcpTerminalHandler handler)
    {
        try { await handler.DisposeAsync().ConfigureAwait(false); } catch { }
    }

    private static async Task<string?> DescribeProcessExitAsync(OwnedProcess proc, CancellationToken cancellationToken)
    {
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token, cancellationToken);
            await proc.WaitForExitAsync(linked.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return null;
        }

        if (proc.ExitSignal is { } signal)
        {
            return $"ACP process exited (signal {signal}, exit code {proc.ExitCode?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "unknown"}).";
        }
        if (proc.ExitCode is { } exitCode)
        {
            return string.Create(System.Globalization.CultureInfo.InvariantCulture, $"ACP process exited (exit code {exitCode}).");
        }
        return null;
    }

    private static bool SafeHasExited(OwnedProcess proc)
    {
        try { return proc.HasExited; }
        catch { return true; }
    }

    private AcpSessionRuntime RequireRuntime() =>
        _runtime ?? throw new InvalidOperationException("ACP session has not been started.");

    private async Task PumpStderrAsync(Stream stream)
    {
        try
        {
            using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: false, bufferSize: 4096, leaveOpen: true);
            while (await reader.ReadLineAsync().ConfigureAwait(false) is { } line)
            {
                line = AcpSignInUrlRedactor.Redact(line);
                lock (_stderrGate)
                {
                    if (_stderr.Length + line.Length + 1 > MaxStderrChars)
                    {
                        var trim = Math.Min(_stderr.Length, MaxStderrChars / 2);
                        _stderr.Remove(0, trim);
                    }
                    _stderr.AppendLine(line);
                }
            }
        }
        catch { /* Stream closed on exit. */ }
    }
}

/// <summary>Remote ACP session communicating over WebSocket (<c>ws</c>/<c>wss</c>) or Streamable HTTP (<c>http</c>/<c>https</c>).</summary>
public sealed class AcpRemoteSession : IAcpSession
{
    private readonly AcpLaunchPlan _plan;
    private readonly IAcpDialect _dialect;
    private readonly AcpSessionCallbacks _callbacks;
    private readonly TaskCompletionSource _processExited = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private static readonly TimeSpan StartupCloseObservationWindow = TimeSpan.FromMilliseconds(30);
    private (AcpSessionRuntime Runtime, Exception Reason)? _runtimeCloseReasonDuringStart;
    private readonly StringBuilder _diagnostics = new();
    private readonly object _diagGate = new();
    private IAcpTransport? _transport;
    private AcpSessionRuntime? _runtime;
    private AcpTerminalHandler? _terminalHandler;
    private enum SessionLifecycleState
    {
        Idle,
        Starting,
        AuthPending,
        Started,
        Disposed,
    }

    private SessionLifecycleState _lifecycleState = SessionLifecycleState.Idle;
    private Action<AcpRuntimeEvent>? _runtimeEventHandler;
    private Task? _disposeTask;
    private Task? _pendingRestartCleanupTask;
    private CancellationTokenSource? _connectingCts;
    private readonly Lock _remoteGate = new();

    public AcpRemoteSession(AcpLaunchPlan plan, IAcpDialect dialect, AcpSessionCallbacks callbacks)
    {
        _plan = plan;
        _dialect = dialect;
        _callbacks = callbacks;
    }

    public event Action<AcpRuntimeEvent>? EventReceived;

    public bool IsConnected
    {
        get
        {
            lock (_remoteGate)
            {
                return _lifecycleState == SessionLifecycleState.Started && _runtime is { IsClosed: false };
            }
        }
    }
    public Task ProcessExited => _processExited.Task;
    public string? SessionId => _runtime?.SessionId;
    public AcpInitializeResult? Initialized => _runtime?.Initialized;
    public AcpSessionModeState? Modes => _runtime?.Modes;
    public IReadOnlyList<AcpSessionConfigOption> ConfigOptions => _runtime?.ConfigOptions ?? [];
    public AcpSessionModelState? Models => _runtime?.Models;
    public IReadOnlyList<AcpAvailableCommand> AvailableCommands => _runtime?.AvailableCommands ?? [];
    public IReadOnlyList<AcpMcpAttachmentStatus> McpAttachments => _runtime?.McpAttachments ?? [];
    public IAcpDialect Dialect => _dialect;
    public string SourceLabel => _plan.SourceLabel;

    public string GetStderrSnapshot()
    {
        lock (_diagGate)
        {
            return _diagnostics.ToString();
        }
    }

    private void AppendDiagnostic(string message)
    {
        if (string.IsNullOrWhiteSpace(message)) return;
        message = AcpSignInUrlRedactor.Redact(message);
        lock (_diagGate)
        {
            if (_diagnostics.Length > 0) _diagnostics.Append('\n');
            _diagnostics.Append(message);
            if (_diagnostics.Length > 64 * 1024)
            {
                _diagnostics.Remove(0, _diagnostics.Length - (64 * 1024));
            }
        }
    }

    public AcpTerminalSnapshot? TryGetTerminalSnapshot(string terminalId) =>
        _terminalHandler?.TryGetSnapshot(terminalId);

    public async Task<AcpSessionStartResult> StartAsync(
        string workingDirectory,
        IReadOnlyList<string>? additionalDirectories = null,
        string? resumeSessionId = null,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(_plan.Endpoint) || !Uri.TryCreate(_plan.Endpoint, UriKind.Absolute, out var uri))
        {
            throw new InvalidOperationException("Remote ACP endpoint URL is missing or invalid.");
        }

        AcpSessionRuntime? retained = null;
        var retainedDied = false;
        lock (_remoteGate)
        {
            ObjectDisposedException.ThrowIf(_lifecycleState == SessionLifecycleState.Disposed, this);
            if (_lifecycleState is SessionLifecycleState.Starting or SessionLifecycleState.Started)
            {
                throw new InvalidOperationException("ACP remote session is already started or starting.");
            }
            if (_lifecycleState == SessionLifecycleState.AuthPending && _runtime is { } existing)
            {
                if (!existing.IsClosingOrClosed) retained = existing;
                else retainedDied = true;
            }
            _lifecycleState = SessionLifecycleState.Starting;
            _runtimeCloseReasonDuringStart = null;
        }
        if (retained is not null)
        {
            AcpSessionStartResult retainedStarted;
            try
            {
                retainedStarted = await retained.StartSessionAsync(workingDirectory, additionalDirectories, resumeSessionId, cancellationToken).ConfigureAwait(false);
            }
            catch (AcpAuthRequiredException)
            {
                lock (_remoteGate) { if (_lifecycleState != SessionLifecycleState.Disposed) _lifecycleState = SessionLifecycleState.AuthPending; }
                throw;
            }
            catch
            {
                await DisposeAsync().ConfigureAwait(false);
                throw;
            }

            AcpConnectionClosedException? retainedStartupClose;
            try
            {
                retainedStartupClose = await CompleteStartupOrGetCloseErrorAsync(retained, cancellationToken).ConfigureAwait(false);
            }
            catch
            {
                await DisposeAsync().ConfigureAwait(false);
                throw;
            }
            if (retainedStartupClose is not null)
            {
                await DisposeAsync().ConfigureAwait(false);
                throw retainedStartupClose;
            }
            return retainedStarted;
        }
        if (retainedDied)
        {
            await TrackRestartCleanupAsync(CleanupRetainedResourcesForRestartAsync).ConfigureAwait(false);
            lock (_remoteGate)
            {
                ObjectDisposedException.ThrowIf(_lifecycleState != SessionLifecycleState.Starting, this);
            }
        }

        IAcpTransport transport;
        try
        {
            if (string.Equals(_plan.Transport, "ws", StringComparison.OrdinalIgnoreCase)
                || string.Equals(_plan.Transport, "websocket", StringComparison.OrdinalIgnoreCase))
            {
                CancellationTokenSource connectCts;
                lock (_remoteGate)
                {
                    ObjectDisposedException.ThrowIf(_lifecycleState != SessionLifecycleState.Starting, this);
                    connectCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                    _connectingCts = connectCts;
                }
                var ws = new AcpWebSocketTransport(uri, _plan.Headers);
                try
                {
                    await ws.ConnectAsync(connectCts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                {
                    try { await ws.DisposeAsync().ConfigureAwait(false); } catch { }
                    lock (_remoteGate)
                    {
                        ObjectDisposedException.ThrowIf(_lifecycleState == SessionLifecycleState.Disposed, this);
                    }
                    throw;
                }
                catch
                {
                    try { await ws.DisposeAsync().ConfigureAwait(false); } catch { }
                    throw;
                }
                finally
                {
                    lock (_remoteGate)
                    {
                        if (ReferenceEquals(_connectingCts, connectCts)) _connectingCts = null;
                    }
                    connectCts.Dispose();
                }
                transport = ws;
            }
            else
            {
                transport = new AcpStreamableHttpTransport(uri, _plan.Headers);
            }
        }
        catch
        {
            lock (_remoteGate)
            {
                if (_lifecycleState == SessionLifecycleState.Starting) _lifecycleState = SessionLifecycleState.Idle;
            }
            throw;
        }

        AcpFileSystemHandler? fsHandler = null;
        if (_callbacks.EnableClientFileSystem)
        {
            fsHandler = new AcpFileSystemHandler(
                _callbacks.AllowedFileSystemRoots,
                _callbacks.TryReadUnsavedBuffer,
                _callbacks.OnFileWritten);
        }
        AcpTerminalHandler? terminalHandler = null;
        if (_callbacks.EnableClientTerminal)
        {
            terminalHandler = new AcpTerminalHandler(workingDirectory, _plan.Environment);
        }

        AcpSessionRuntime runtime;
        try
        {
            runtime = new AcpSessionRuntime(
                transport,
                new AcpSessionRuntimeOptions
                {
                    Dialect = _dialect,
                    PermissionStrategy = _plan.PermissionStrategy,
                    PreferredProtocolVersion = _callbacks.PreferredProtocolVersion,
                    EnableFormElicitation = _callbacks.EnableFormElicitation,
                    EnableUrlElicitation = _callbacks.EnableUrlElicitation,
                    EnablePromptSuggestions = _callbacks.EnablePromptSuggestions,
                    EnableClientFileSystem = _callbacks.EnableClientFileSystem,
                    EnableClientTerminal = _callbacks.EnableClientTerminal,
                    EnableTerminalAuth = _callbacks.EnableTerminalAuth,
                    EnableWireLogging = _callbacks.EnableWireLogging,
                    OnWireLog = _callbacks.OnWireLog,
                    AgentVersion = _plan.AgentVersion,
                    InitializeTimeout = _plan.InitializeTimeout ?? TimeSpan.FromSeconds(60),
                    Environment = _plan.Environment,
                    McpServers = _callbacks.McpServers,
                    FileSystemHandler = fsHandler,
                    TerminalHandler = terminalHandler,
                    GetActivePermissionMode = _callbacks.GetActivePermissionMode,
                    AutoApproveToolCall = _callbacks.AutoApproveToolCall,
                    OnPermissionRequest = _callbacks.OnPermissionRequest,
                    OnQuestionRequest = _callbacks.OnQuestionRequest,
                    OnFormElicitationRequest = _callbacks.OnFormElicitationRequest,
                    OnUrlElicitationRequest = _callbacks.OnUrlElicitationRequest,
                });
        }
        catch
        {
            if (terminalHandler is not null)
            {
                try { await terminalHandler.DisposeAsync().ConfigureAwait(false); } catch { }
            }
            try { await transport.DisposeAsync().ConfigureAwait(false); } catch { }
            lock (_remoteGate)
            {
                if (_lifecycleState == SessionLifecycleState.Starting) _lifecycleState = SessionLifecycleState.Idle;
            }
            throw;
        }
        void OnRuntimeEvent(AcpRuntimeEvent evt)
        {
            var disposeOnClose = false;
            bool isCurrent;
            lock (_remoteGate)
            {
                isCurrent = ReferenceEquals(_runtime, runtime) && _lifecycleState != SessionLifecycleState.Disposed;
                if (isCurrent && evt is AcpClosedEvent closed)
                {
                    if (_lifecycleState == SessionLifecycleState.Starting)
                    {
                        _runtimeCloseReasonDuringStart = (runtime, closed.Reason);
                    }
                    if (_lifecycleState == SessionLifecycleState.Started)
                    {
                        _processExited.TrySetResult();
                    }
                    disposeOnClose = _lifecycleState == SessionLifecycleState.Started;
                }
            }
            if (!isCurrent) return;
            if (evt is AcpDiagnosticEvent diag)
            {
                AppendDiagnostic(diag.Message);
            }
            try
            {
                EventReceived?.Invoke(evt);
            }
            finally
            {
                if (disposeOnClose)
                {
                    _ = Task.Run(async () =>
                    {
                        try { await DisposeAsync().ConfigureAwait(false); } catch { }
                    });
                }
            }
        }
        runtime.EventReceived += OnRuntimeEvent;

        var adopted = false;
        lock (_remoteGate)
        {
            if (_lifecycleState == SessionLifecycleState.Starting)
            {
                _transport = transport;
                _terminalHandler = terminalHandler;
                _runtime = runtime;
                _runtimeEventHandler = OnRuntimeEvent;
                adopted = true;
            }
        }
        if (!adopted)
        {
            try { await runtime.DisposeAsync().ConfigureAwait(false); } catch { }
            try { await transport.DisposeAsync().ConfigureAwait(false); } catch { }
            if (terminalHandler is not null)
            {
                try { await terminalHandler.DisposeAsync().ConfigureAwait(false); } catch { }
            }
            throw new ObjectDisposedException(GetType().FullName);
        }
        runtime.Start();

        AcpSessionStartResult started;
        try
        {
            started = await runtime.StartSessionAsync(workingDirectory, additionalDirectories, resumeSessionId, cancellationToken).ConfigureAwait(false);
        }
        catch (AcpAuthRequiredException)
        {
            lock (_remoteGate) { if (_lifecycleState != SessionLifecycleState.Disposed) _lifecycleState = SessionLifecycleState.AuthPending; }
            throw;
        }
        catch
        {
            await DisposeAsync().ConfigureAwait(false);
            throw;
        }

        AcpConnectionClosedException? startupClose;
        try
        {
            startupClose = await CompleteStartupOrGetCloseErrorAsync(runtime, cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            await DisposeAsync().ConfigureAwait(false);
            throw;
        }
        if (startupClose is not null)
        {
            await DisposeAsync().ConfigureAwait(false);
            throw startupClose;
        }
        return started;
    }

    private async Task<AcpConnectionClosedException?> CompleteStartupOrGetCloseErrorAsync(
        AcpSessionRuntime runtime,
        CancellationToken cancellationToken)
    {
        var window = _callbacks.StartupCloseObservationWindowOverride ?? StartupCloseObservationWindow;
        await Task.Delay(window, cancellationToken).ConfigureAwait(false);
        await WaitForObservedStartupCloseAsync(runtime, cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        lock (_remoteGate)
        {
            if (_lifecycleState == SessionLifecycleState.Disposed)
            {
                return new AcpConnectionClosedException("ACP remote session was disposed during startup.");
            }
            if (!ReferenceEquals(_runtime, runtime))
            {
                return new AcpConnectionClosedException("ACP remote session runtime was replaced during startup.");
            }
            if (_runtimeCloseReasonDuringStart is { } closeDuringStart
                && ReferenceEquals(closeDuringStart.Runtime, runtime))
            {
                return closeDuringStart.Reason as AcpConnectionClosedException
                    ?? new AcpConnectionClosedException($"ACP transport closed during session startup: {closeDuringStart.Reason.Message}", closeDuringStart.Reason);
            }
            if (runtime.IsClosingOrClosed)
            {
                return runtime.ClosedError as AcpConnectionClosedException
                    ?? new AcpConnectionClosedException(
                        runtime.ClosedError is null
                            ? "ACP transport closed during session startup."
                            : $"ACP transport closed during session startup: {runtime.ClosedError.Message}",
                        runtime.ClosedError);
            }
            _lifecycleState = SessionLifecycleState.Started;
            return null;
        }
    }

    private static async Task WaitForObservedStartupCloseAsync(AcpSessionRuntime runtime, CancellationToken cancellationToken)
    {
        if (!runtime.IsClosingOrClosed || runtime.IsClosed) return;
        using var timeout = new CancellationTokenSource(TimeSpan.FromMilliseconds(300));
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token, cancellationToken);
        try
        {
            while (!runtime.IsClosed)
            {
                await Task.Delay(2, linked.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
        }
    }

    private async Task TrackRestartCleanupAsync(Func<Task> cleanupFactory)
    {
        Task cleanup;
        lock (_remoteGate)
        {
            cleanup = cleanupFactory();
            _pendingRestartCleanupTask = cleanup;
        }
        try
        {
            await cleanup.ConfigureAwait(false);
        }
        finally
        {
            lock (_remoteGate)
            {
                if (ReferenceEquals(_pendingRestartCleanupTask, cleanup)) _pendingRestartCleanupTask = null;
            }
        }
    }

    private async Task CleanupRetainedResourcesForRestartAsync()
    {
        IAcpTransport? transport;
        AcpSessionRuntime? runtime;
        AcpTerminalHandler? terminal;
        Action<AcpRuntimeEvent>? runtimeEventHandler;
        lock (_remoteGate)
        {
            transport = _transport;
            runtime = _runtime;
            terminal = _terminalHandler;
            runtimeEventHandler = _runtimeEventHandler;
            _transport = null;
            _runtime = null;
            _terminalHandler = null;
            _runtimeEventHandler = null;
        }
        if (runtime is not null)
        {
            if (runtimeEventHandler is not null)
            {
                try { runtime.EventReceived -= runtimeEventHandler; } catch { }
            }
            try { await runtime.DisposeAsync().ConfigureAwait(false); } catch { }
        }
        if (transport is not null)
        {
            try { await transport.DisposeAsync().ConfigureAwait(false); } catch { }
        }
        if (terminal is not null)
        {
            try { await terminal.DisposeAsync().ConfigureAwait(false); } catch { }
        }
    }

    public Task<AcpPromptResult> PromptAsync(
        string text,
        IReadOnlyList<AcpPromptAttachment>? attachments = null,
        CancellationToken cancellationToken = default) =>
        RequireRuntime().PromptAsync(text, attachments, cancellationToken);

    public Task<AcpPromptResult> PromptWithSubmissionCallbackAsync(
        string text,
        IReadOnlyList<AcpPromptAttachment>? attachments,
        Action? onPromptWritten,
        CancellationToken cancellationToken = default) =>
        RequireRuntime().PromptAsync(text, attachments, cancellationToken, onPromptWritten);

    public Task CancelAsync() => _runtime?.CancelAsync() ?? Task.CompletedTask;

    public Task SetModeAsync(string modeId, CancellationToken cancellationToken = default) =>
        RequireRuntime().SetModeAsync(modeId, cancellationToken);

    public Task SetModelAsync(string modelId, CancellationToken cancellationToken = default) =>
        RequireRuntime().SetModelAsync(modelId, cancellationToken);

    public Task SetConfigOptionAsync(string configId, string value, CancellationToken cancellationToken = default) =>
        RequireRuntime().SetConfigOptionAsync(configId, value, cancellationToken);

    public Task SetBooleanConfigOptionAsync(string configId, bool value, CancellationToken cancellationToken = default) =>
        RequireRuntime().SetBooleanConfigOptionAsync(configId, value, cancellationToken);

    public Task AuthenticateAsync(string methodId, IReadOnlyDictionary<string, string>? meta = null, CancellationToken cancellationToken = default) =>
        RequireRuntime().AuthenticateAsync(methodId, meta, cancellationToken);

    public Task LogoutAsync(CancellationToken cancellationToken = default) =>
        RequireRuntime().LogoutAsync(cancellationToken);

    public Task<AcpSessionListResult> ListSessionsAsync(string? workingDirectory = null, string? cursor = null, CancellationToken cancellationToken = default) =>
        RequireRuntime().ListSessionsAsync(workingDirectory, cursor, cancellationToken);

    public Task<AcpSessionStartResult> ForkSessionAsync(string? workingDirectory = null, string? cursorId = null, CancellationToken cancellationToken = default) =>
        RequireRuntime().ForkSessionAsync(sessionId: null, workingDirectory: workingDirectory, cursorId: cursorId, cancellationToken: cancellationToken);

    public Task CloseSessionAsync(CancellationToken cancellationToken = default) =>
        _runtime?.CloseSessionAsync(cancellationToken: cancellationToken) ?? Task.CompletedTask;

    public Task DeleteSessionAsync(string sessionId, CancellationToken cancellationToken = default) =>
        RequireRuntime().DeleteSessionAsync(sessionId, cancellationToken);

    public Task ArchiveSessionAsync(CancellationToken cancellationToken = default) =>
        RequireRuntime().ArchiveSessionAsync(cancellationToken: cancellationToken);

    public ValueTask DisposeAsync()
    {
        return new ValueTask(EnsureDisposeTask());
    }

    private Task EnsureDisposeTask()
    {
        TaskCompletionSource completion;
        CancellationTokenSource? connectingCts;
        lock (_remoteGate)
        {
            if (_disposeTask is not null) return _disposeTask;
            _lifecycleState = SessionLifecycleState.Disposed;
            connectingCts = _connectingCts;
            _connectingCts = null;
            completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _disposeTask = completion.Task;
        }
        if (connectingCts is not null)
        {
            try { connectingCts.Cancel(); } catch (ObjectDisposedException) { }
        }
        _ = Task.Run(async () =>
        {
            try
            {
                Task? pendingRestartCleanup;
                AcpSessionRuntime? rt;
                AcpTerminalHandler? termHandler;
                IAcpTransport? transport;
                Action<AcpRuntimeEvent>? runtimeEventHandler;
                lock (_remoteGate)
                {
                    pendingRestartCleanup = _pendingRestartCleanupTask;
                    rt = _runtime;
                    termHandler = _terminalHandler;
                    transport = _transport;
                    runtimeEventHandler = _runtimeEventHandler;
                    _runtime = null;
                    _terminalHandler = null;
                    _transport = null;
                    _runtimeEventHandler = null;
                }
                if (pendingRestartCleanup is not null)
                {
                    try { await pendingRestartCleanup.ConfigureAwait(false); } catch { }
                }
                if (rt is not null && runtimeEventHandler is not null)
                {
                    try { rt.EventReceived -= runtimeEventHandler; } catch { }
                }
                if (rt is not null)
                {
                    try { await rt.CancelAsync().ConfigureAwait(false); } catch { }
                    try
                    {
                        using var closeCts = new CancellationTokenSource(TimeSpan.FromMilliseconds(200));
                        await rt.CloseSessionAsync(cancellationToken: closeCts.Token).ConfigureAwait(false);
                    }
                    catch { }
                    rt.DrainNotifications();
                    try { await rt.DisposeAsync().ConfigureAwait(false); } catch { }
                }
                if (termHandler is not null)
                {
                    try { await termHandler.DisposeAsync().ConfigureAwait(false); } catch { }
                }
                if (transport is not null)
                {
                    try { await transport.DisposeAsync().ConfigureAwait(false); } catch { }
                }
            }
            finally
            {
                _processExited.TrySetResult();
                completion.TrySetResult();
            }
        });
        return completion.Task;
    }

    private AcpSessionRuntime RequireRuntime() =>
        _runtime ?? throw new InvalidOperationException("ACP remote session has not been started.");
}
