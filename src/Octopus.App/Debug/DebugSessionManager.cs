using System.Collections.Concurrent;
using System.Diagnostics;
using Octopus.App.Common;
using Octopus.App.Services;
using Octopus.Platform;
using Octopus.Storage;

namespace Octopus.App.Debug;

/// <summary>Lifecycle state of a project's debug session.</summary>
public enum DebugSessionStatus
{
    Idle,
    Starting,
    Running,
    Paused,
    Terminated,
    Error,
}

/// <summary>Launch parameters for starting a P0 local debug session.</summary>
public sealed record DebugLaunchConfig(
    string ProjectRoot,
    string Program,
    IReadOnlyList<string>? Args = null,
    string? Cwd = null,
    IReadOnlyDictionary<string, string>? Env = null,
    bool StopAtEntry = false,
    bool BuildBeforeLaunch = false,
    string? BuildCommand = null,
    string? AdapterId = null,
    string? Name = null);

/// <summary>Immutable snapshot of one project's debug session state.</summary>
public sealed record DebugSessionSnapshot(
    string ProjectRoot,
    DebugSessionStatus Status,
    string? AdapterId = null,
    int? PausedThreadId = null,
    int? PausedFrameId = null,
    string? PausedSourcePath = null,
    int? PausedLine = null,
    int? PausedColumn = null,
    string? PausedReason = null,
    string? ErrorMessage = null,
    IReadOnlyList<DapThread>? Threads = null,
    IReadOnlyList<DapStackFrame>? CallStack = null,
    IReadOnlyList<DapScope>? Scopes = null,
    IReadOnlyList<DapVariable>? Locals = null)
{
    public IReadOnlyList<DapThread> SafeThreads => Threads ?? [];
    public IReadOnlyList<DapStackFrame> SafeCallStack => CallStack ?? [];
    public IReadOnlyList<DapScope> SafeScopes => Scopes ?? [];
    public IReadOnlyList<DapVariable> SafeLocals => Locals ?? [];

    public bool IsActive => Status is DebugSessionStatus.Starting or DebugSessionStatus.Running or DebugSessionStatus.Paused;

    public static DebugSessionSnapshot Idle(string projectRoot) => new(projectRoot, DebugSessionStatus.Idle);
}

public sealed class DebugSessionStateChangedEventArgs(string projectRoot, DebugSessionSnapshot snapshot) : EventArgs
{
    public string ProjectRoot { get; } = projectRoot;
    public DebugSessionSnapshot Snapshot { get; } = snapshot;
}

public sealed class DebugOutputEventArgs(string projectRoot, string category, string text) : EventArgs
{
    public string ProjectRoot { get; } = projectRoot;
    public string Category { get; } = category;
    public string Text { get; } = text;
}

/// <summary>Abstraction over a stdio debug adapter connection (real process or in-process test stream pair).</summary>
public interface IDebugAdapterConnection : IAsyncDisposable
{
    /// <summary>Adapter stdout stream read by <see cref="DapProtocolClient"/>.</summary>
    Stream Input { get; }
    /// <summary>Adapter stdin stream written by <see cref="DapProtocolClient"/>.</summary>
    Stream Output { get; }
    bool LeaveStreamsOpen { get; }
    void Kill();
}

/// <summary>Context passed to an adapter connection factory when starting a session.</summary>
public sealed record DebugAdapterLaunchContext(
    DebugAdapterSpec Spec,
    string ExecutablePath,
    DebugLaunchConfig Config,
    IReadOnlyDictionary<string, string> Environment,
    string? SearchPath);

/// <summary>Manages P0 local DAP debug sessions (1 active session per project).</summary>
public interface IDebugSessionManager : IDisposable
{
    event EventHandler<DebugSessionStateChangedEventArgs>? StateChanged;
    event EventHandler<DebugOutputEventArgs>? OutputReceived;

    Task<IReadOnlyList<DetectedDebugAdapter>> DetectAdaptersAsync(CancellationToken cancellationToken = default);
    DebugSessionSnapshot GetSnapshot(string? projectRoot);
    DebugSessionSnapshot? GetPausedSnapshotForFile(string filePath);

    Task<DebugSessionSnapshot> StartAsync(DebugLaunchConfig config, CancellationToken cancellationToken = default);
    Task ContinueAsync(string projectRoot, CancellationToken cancellationToken = default);
    Task StepOverAsync(string projectRoot, CancellationToken cancellationToken = default);
    Task StepInAsync(string projectRoot, CancellationToken cancellationToken = default);
    Task StepOutAsync(string projectRoot, CancellationToken cancellationToken = default);
    Task PauseAsync(string projectRoot, CancellationToken cancellationToken = default);
    Task StopAsync(string projectRoot, CancellationToken cancellationToken = default);
    Task SelectFrameAsync(string projectRoot, int frameId, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<DapVariable>> GetVariablesAsync(string projectRoot, int variablesReference, CancellationToken cancellationToken = default);
    Task<DapEvaluateResult> EvaluateAsync(string projectRoot, string expression, int? frameId = null, CancellationToken cancellationToken = default);
    void StopAll();
}

/// <summary>
/// Production DAP session manager mirroring <see cref="Octopus.App.Files.Lsp.LanguageServerManager"/>:
/// resolves adapters via login PATH + <see cref="IExecutableLocator"/>, maintains at most one active debug session
/// per project, synchronizes <see cref="IBreakpointStore"/> changes live, fetches call stack/scopes/locals on stop,
/// and jumps the editor via <see cref="IItemOpener"/>.
/// </summary>
public sealed class DebugSessionManager : IDebugSessionManager
{
    private static readonly StringComparer PathKeyComparer =
        OperatingSystem.IsLinux() ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase;

    private readonly ISettingsStore _settings;
    private readonly IExecutableLocator _locator;
    private readonly ILoginEnvironment _loginEnvironment;
    private readonly IBreakpointStore _breakpoints;
    private readonly IItemOpener? _opener;
    private readonly UiContext _ui = new();
    private readonly Func<DebugAdapterLaunchContext, CancellationToken, Task<IDebugAdapterConnection>> _connectionFactory;
    private readonly Func<string, string, IReadOnlyDictionary<string, string>, Action<string, string>, CancellationToken, Task<int>> _buildRunner;
    private readonly ConcurrentDictionary<string, ActiveSession> _sessions = new(PathKeyComparer);
    private readonly ConcurrentDictionary<string, DebugSessionSnapshot> _snapshots = new(PathKeyComparer);
    private bool _disposed;

    public DebugSessionManager(
        ISettingsStore settings,
        IExecutableLocator locator,
        ILoginEnvironment loginEnvironment,
        IBreakpointStore breakpoints,
        IItemOpener? opener = null)
        : this(settings, locator, loginEnvironment, breakpoints, opener, connectionFactory: null, buildRunner: null)
    {
    }

    internal DebugSessionManager(
        ISettingsStore settings,
        IExecutableLocator locator,
        ILoginEnvironment loginEnvironment,
        IBreakpointStore breakpoints,
        IItemOpener? opener,
        Func<DebugAdapterLaunchContext, CancellationToken, Task<IDebugAdapterConnection>>? connectionFactory,
        Func<string, string, IReadOnlyDictionary<string, string>, Action<string, string>, CancellationToken, Task<int>>? buildRunner = null)
    {
        _settings = settings;
        _locator = locator;
        _loginEnvironment = loginEnvironment;
        _breakpoints = breakpoints;
        _opener = opener;
        _connectionFactory = connectionFactory ?? LaunchProcessAdapterAsync;
        _buildRunner = buildRunner ?? RunBuildProcessAsync;
        _breakpoints.Changed += OnBreakpointsChanged;
        _settings.Changed += OnSettingsChanged;
    }

    public event EventHandler<DebugSessionStateChangedEventArgs>? StateChanged;
    public event EventHandler<DebugOutputEventArgs>? OutputReceived;

    public async Task<IReadOnlyList<DetectedDebugAdapter>> DetectAdaptersAsync(CancellationToken cancellationToken = default)
    {
        var path = await GetSearchPathAsync(cancellationToken).ConfigureAwait(false);
        return await Task.Run(() =>
        {
            List<DetectedDebugAdapter> results = [with(capacity: DebugAdapterCatalog.All.Count)];
            foreach (var spec in DebugAdapterCatalog.All)
            {
                var found = _locator.FindAll(spec.Executable, path).FirstOrDefault();
                results.Add(new DetectedDebugAdapter(spec, found));
            }
            return (IReadOnlyList<DetectedDebugAdapter>)results;
        }, cancellationToken).ConfigureAwait(false);
    }

    public DebugSessionSnapshot GetSnapshot(string? projectRoot)
    {
        if (string.IsNullOrWhiteSpace(projectRoot))
        {
            return DebugSessionSnapshot.Idle("");
        }
        var key = BreakpointStore.NormalizePath(projectRoot);
        return _snapshots.TryGetValue(key, out var snap) ? snap : DebugSessionSnapshot.Idle(key);
    }

    public DebugSessionSnapshot? GetPausedSnapshotForFile(string filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath)) return null;
        var normalized = BreakpointStore.NormalizePath(filePath);
        foreach (var (_, snap) in _snapshots)
        {
            if (snap.Status == DebugSessionStatus.Paused
                && !string.IsNullOrWhiteSpace(snap.PausedSourcePath)
                && PathKeyComparer.Equals(BreakpointStore.NormalizePath(snap.PausedSourcePath), normalized))
            {
                return snap;
            }
        }
        return null;
    }

    public async Task<DebugSessionSnapshot> StartAsync(DebugLaunchConfig config, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(config);
        ObjectDisposedException.ThrowIf(_disposed, this);

        var rootKey = BreakpointStore.NormalizePath(config.ProjectRoot);
        if (!_settings.Current.Experiments.Debugger)
        {
            return PublishSnapshot(new DebugSessionSnapshot(
                rootKey,
                DebugSessionStatus.Error,
                ErrorMessage: "Debugger experiment is disabled in Settings → Experiments."));
        }

        if (string.IsNullOrWhiteSpace(config.Program))
        {
            return PublishSnapshot(new DebugSessionSnapshot(
                rootKey,
                DebugSessionStatus.Error,
                ErrorMessage: "Target program path is required."));
        }

        // Enforce 1 active session per project in P0.
        if (_sessions.ContainsKey(rootKey))
        {
            await StopAsync(rootKey, cancellationToken).ConfigureAwait(false);
        }

        var spec = DebugAdapterCatalog.Find(config.AdapterId) ?? DebugAdapterCatalog.Default;
        PublishSnapshot(new DebugSessionSnapshot(rootKey, DebugSessionStatus.Starting, AdapterId: spec.Id));

        var env = await _loginEnvironment.GetAsync(cancellationToken).ConfigureAwait(false);
        var searchPath = await GetSearchPathAsync(cancellationToken).ConfigureAwait(false);
        var executablePath = _locator.FindAll(spec.Executable, searchPath).FirstOrDefault();
        if (executablePath is null)
        {
            var detected = new DetectedDebugAdapter(spec, null);
            var hint = detected.FormatInstallHint();
            return PublishSnapshot(new DebugSessionSnapshot(
                rootKey,
                DebugSessionStatus.Error,
                AdapterId: spec.Id,
                ErrorMessage: $"{spec.Executable} was not found on PATH. Install hint: {hint}"));
        }

        var workingDir = string.IsNullOrWhiteSpace(config.Cwd)
            ? rootKey
            : (Path.IsPathRooted(config.Cwd) ? config.Cwd : Path.GetFullPath(Path.Combine(rootKey, config.Cwd)));

        if (config.BuildBeforeLaunch)
        {
            var buildCmd = string.IsNullOrWhiteSpace(config.BuildCommand) ? "dotnet build" : config.BuildCommand.Trim();
            EmitOutput(rootKey, "console", $"[build] {buildCmd}\n");
            var buildEnv = new Dictionary<string, string>(env, StringComparer.Ordinal);
            if (searchPath is not null) buildEnv["PATH"] = searchPath;
            var exitCode = await _buildRunner(
                buildCmd,
                workingDir,
                buildEnv,
                (cat, text) => EmitOutput(rootKey, cat, text),
                cancellationToken).ConfigureAwait(false);
            if (exitCode != 0)
            {
                return PublishSnapshot(new DebugSessionSnapshot(
                    rootKey,
                    DebugSessionStatus.Error,
                    AdapterId: spec.Id,
                    ErrorMessage: $"Pre-launch build failed with exit code {exitCode}."));
            }
        }

        IDebugAdapterConnection? connection = null;
        DapProtocolClient? client = null;
        ActiveSession? session = null;
        try
        {
            var launchCtx = new DebugAdapterLaunchContext(spec, executablePath, config, env, searchPath);
            connection = await _connectionFactory(launchCtx, cancellationToken).ConfigureAwait(false);
            client = new DapProtocolClient(connection.Input, connection.Output, leaveOpen: connection.LeaveStreamsOpen);
            session = new ActiveSession(rootKey, spec, connection, client);
            _sessions[rootKey] = session;

            var initializedTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var configured = 0;

            async Task EnsureConfiguredAsync(CancellationToken ct)
            {
                if (Interlocked.Exchange(ref configured, 1) != 0) return;
                await SyncAllProjectBreakpointsAsync(session, ct).ConfigureAwait(false);
                if (session.Capabilities.SupportsConfigurationDoneRequest)
                {
                    await client.ConfigurationDoneAsync(ct).ConfigureAwait(false);
                }
            }

            client.Initialized += () =>
            {
                initializedTcs.TrySetResult();
            };
            client.Stopped += e => _ = HandleStoppedAsync(session, e);
            client.Continued += _ => HandleContinued(session);
            client.Output += e => EmitOutput(rootKey, e.Category, e.Output);
            client.BreakpointChanged += e => _breakpoints.UpdateSingleBreakpoint(rootKey, e.Breakpoint);
            client.Terminated += evt => _ = HandleTerminatedAsync(session);
            client.Exited += e => EmitOutput(rootKey, "console", $"Process exited with code {e.ExitCode}.\n");
            client.Disconnected += err => _ = HandleTerminatedAsync(session);

            // Step 1: initialize
            session.Capabilities = await client.InitializeAsync(
                new DapInitializeOptions(AdapterId: spec.AdapterType),
                cancellationToken).ConfigureAwait(false);

            var programPath = Path.IsPathRooted(config.Program)
                ? config.Program
                : Path.GetFullPath(Path.Combine(workingDir, config.Program));
            var launchReq = new DapLaunchRequest(
                Program: programPath,
                Args: config.Args,
                Cwd: workingDir,
                Env: config.Env,
                StopAtEntry: config.StopAtEntry,
                Console: "internalConsole",
                AdapterType: spec.AdapterType,
                Name: config.Name ?? Path.GetFileName(programPath));

            // Step 2: coordinate initialized -> setBreakpoints -> configurationDone + launch.
            // Adapters may emit `initialized` either right after `initialize` or after `launch` arrives.
            if (initializedTcs.Task.IsCompleted
                || await Task.WhenAny(initializedTcs.Task, Task.Delay(25, cancellationToken)).ConfigureAwait(false) == initializedTcs.Task)
            {
                await EnsureConfiguredAsync(cancellationToken).ConfigureAwait(false);
                await client.LaunchAsync(launchReq, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                var launchTask = client.LaunchAsync(launchReq, cancellationToken);
                var configTask = Task.Run(async () =>
                {
                    var winner = await Task.WhenAny(initializedTcs.Task, launchTask).ConfigureAwait(false);
                    if (winner == initializedTcs.Task)
                    {
                        await EnsureConfiguredAsync(cancellationToken).ConfigureAwait(false);
                    }
                }, cancellationToken);

                await launchTask.ConfigureAwait(false);
                await configTask.ConfigureAwait(false);
                await EnsureConfiguredAsync(cancellationToken).ConfigureAwait(false);
            }

            if (session.IsTerminated)
            {
                return GetSnapshot(rootKey);
            }

            // Do not overwrite if a `stopped` event (e.g. stopAtEntry) already transitioned the session to Paused.
            if (GetSnapshot(rootKey).Status == DebugSessionStatus.Starting)
            {
                return PublishSnapshot(new DebugSessionSnapshot(
                    rootKey,
                    DebugSessionStatus.Running,
                    AdapterId: spec.Id));
            }
            return GetSnapshot(rootKey);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            if (session is not null)
            {
                _sessions.TryRemove(new KeyValuePair<string, ActiveSession>(rootKey, session));
                await session.DisposeAsync().ConfigureAwait(false);
            }
            else
            {
                if (client is not null) await client.DisposeAsync().ConfigureAwait(false);
                if (connection is not null) await connection.DisposeAsync().ConfigureAwait(false);
            }
            _breakpoints.ResetVerification(rootKey);
            return PublishSnapshot(new DebugSessionSnapshot(
                rootKey,
                DebugSessionStatus.Error,
                AdapterId: spec.Id,
                ErrorMessage: ex.Message));
        }
    }

    public async Task ContinueAsync(string projectRoot, CancellationToken cancellationToken = default)
    {
        if (!TryGetSession(projectRoot, out var session, out var rootKey)) return;
        var threadId = ResolveActiveThreadId(rootKey);
        await session.Client.ContinueAsync(threadId, cancellationToken).ConfigureAwait(false);
        HandleContinued(session);
    }

    public async Task StepOverAsync(string projectRoot, CancellationToken cancellationToken = default)
    {
        if (!TryGetSession(projectRoot, out var session, out var rootKey)) return;
        var threadId = ResolveActiveThreadId(rootKey);
        await session.Client.NextAsync(threadId, cancellationToken).ConfigureAwait(false);
        HandleContinued(session);
    }

    public async Task StepInAsync(string projectRoot, CancellationToken cancellationToken = default)
    {
        if (!TryGetSession(projectRoot, out var session, out var rootKey)) return;
        var threadId = ResolveActiveThreadId(rootKey);
        await session.Client.StepInAsync(threadId, cancellationToken).ConfigureAwait(false);
        HandleContinued(session);
    }

    public async Task StepOutAsync(string projectRoot, CancellationToken cancellationToken = default)
    {
        if (!TryGetSession(projectRoot, out var session, out var rootKey)) return;
        var threadId = ResolveActiveThreadId(rootKey);
        await session.Client.StepOutAsync(threadId, cancellationToken).ConfigureAwait(false);
        HandleContinued(session);
    }

    public async Task PauseAsync(string projectRoot, CancellationToken cancellationToken = default)
    {
        if (!TryGetSession(projectRoot, out var session, out var rootKey)) return;
        var threadId = ResolveActiveThreadId(rootKey);
        await session.Client.PauseAsync(threadId, cancellationToken).ConfigureAwait(false);
    }

    public async Task StopAsync(string projectRoot, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(projectRoot)) return;
        var rootKey = BreakpointStore.NormalizePath(projectRoot);
        if (!_sessions.TryRemove(rootKey, out var session))
        {
            if (GetSnapshot(rootKey).IsActive)
            {
                PublishSnapshot(new DebugSessionSnapshot(rootKey, DebugSessionStatus.Terminated));
            }
            return;
        }
        session.MarkTerminated();
        try
        {
            if (session.Client.IsConnected)
            {
                if (session.Capabilities.SupportsTerminateRequest)
                {
                    try { await session.Client.TerminateAsync(restart: false, cancellationToken).ConfigureAwait(false); }
                    catch (Exception) { }
                }
                if (session.Client.IsConnected)
                {
                    try { await session.Client.DisconnectAsync(terminateDebuggee: true, cancellationToken).ConfigureAwait(false); }
                    catch (Exception) { }
                }
            }
        }
        finally
        {
            await session.DisposeAsync().ConfigureAwait(false);
            _breakpoints.ResetVerification(rootKey);
            PublishSnapshot(new DebugSessionSnapshot(rootKey, DebugSessionStatus.Terminated, AdapterId: session.Spec.Id));
        }
    }

    public async Task SelectFrameAsync(string projectRoot, int frameId, CancellationToken cancellationToken = default)
    {
        if (!TryGetSession(projectRoot, out var session, out var rootKey)) return;
        var current = GetSnapshot(rootKey);
        if (current.Status != DebugSessionStatus.Paused) return;

        var frame = current.SafeCallStack.FirstOrDefault(f => f.Id == frameId);
        if (frame is null) return;

        var (scopes, locals) = await FetchScopesAndLocalsAsync(session.Client, frame.Id, cancellationToken).ConfigureAwait(false);
        if (session.IsTerminated) return;

        PublishSnapshot(current with
        {
            PausedFrameId = frame.Id,
            PausedSourcePath = frame.Source?.Path,
            PausedLine = frame.Line > 0 ? frame.Line : null,
            PausedColumn = frame.Column > 0 ? frame.Column : null,
            Scopes = scopes,
            Locals = locals,
        });

        JumpToFrame(frame);
    }

    public async Task<IReadOnlyList<DapVariable>> GetVariablesAsync(
        string projectRoot,
        int variablesReference,
        CancellationToken cancellationToken = default)
    {
        if (variablesReference <= 0 || !TryGetSession(projectRoot, out var session, out _)) return [];
        return await session.Client.VariablesAsync(variablesReference, cancellationToken: cancellationToken).ConfigureAwait(false);
    }

    public async Task<DapEvaluateResult> EvaluateAsync(
        string projectRoot,
        string expression,
        int? frameId = null,
        CancellationToken cancellationToken = default)
    {
        if (!TryGetSession(projectRoot, out var session, out var rootKey))
        {
            throw new InvalidOperationException("No active debug session for this project.");
        }
        var effectiveFrame = frameId ?? GetSnapshot(rootKey).PausedFrameId;
        return await session.Client.EvaluateAsync(expression, effectiveFrame, "repl", cancellationToken).ConfigureAwait(false);
    }

    public void StopAll()
    {
        foreach (var (key, session) in _sessions.ToArray())
        {
            if (!_sessions.TryRemove(key, out _)) continue;
            session.MarkTerminated();
            _ = Task.Run(async () =>
            {
                try
                {
                    if (session.Client.IsConnected)
                    {
                        await session.Client.DisconnectAsync(terminateDebuggee: true).ConfigureAwait(false);
                    }
                }
                catch (Exception) { }
                await session.DisposeAsync().ConfigureAwait(false);
            });
            _breakpoints.ResetVerification(key);
            PublishSnapshot(new DebugSessionSnapshot(key, DebugSessionStatus.Terminated, AdapterId: session.Spec.Id));
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _breakpoints.Changed -= OnBreakpointsChanged;
        _settings.Changed -= OnSettingsChanged;
        StopAll();
    }

    // ---- Internal event handlers & helpers ---------------------------------------------------------------------

    private async Task HandleStoppedAsync(ActiveSession session, DapStoppedEvent stopped)
    {
        if (session.IsTerminated) return;
        try
        {
            var threads = await session.Client.ThreadsAsync().ConfigureAwait(false);
            var threadId = stopped.ThreadId ?? threads.FirstOrDefault()?.Id ?? 1;
            var frames = await session.Client.StackTraceAsync(threadId).ConfigureAwait(false);
            var topFrame = frames.FirstOrDefault();

            IReadOnlyList<DapScope> scopes = [];
            IReadOnlyList<DapVariable> locals = [];
            if (topFrame is not null)
            {
                (scopes, locals) = await FetchScopesAndLocalsAsync(session.Client, topFrame.Id, CancellationToken.None).ConfigureAwait(false);
            }
            if (session.IsTerminated) return;

            PublishSnapshot(new DebugSessionSnapshot(
                ProjectRoot: session.ProjectRoot,
                Status: DebugSessionStatus.Paused,
                AdapterId: session.Spec.Id,
                PausedThreadId: threadId,
                PausedFrameId: topFrame?.Id,
                PausedSourcePath: topFrame?.Source?.Path,
                PausedLine: topFrame is { Line: > 0 } ? topFrame.Line : null,
                PausedColumn: topFrame is { Column: > 0 } ? topFrame.Column : null,
                PausedReason: stopped.Reason,
                Threads: threads,
                CallStack: frames,
                Scopes: scopes,
                Locals: locals));

            if (topFrame is not null)
            {
                JumpToFrame(topFrame);
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            if (!session.IsTerminated)
            {
                EmitOutput(session.ProjectRoot, "stderr", $"Failed to inspect stopped frame: {ex.Message}\n");
            }
        }
    }

    private void HandleContinued(ActiveSession session)
    {
        if (session.IsTerminated) return;
        var current = GetSnapshot(session.ProjectRoot);
        if (current.Status == DebugSessionStatus.Paused)
        {
            PublishSnapshot(new DebugSessionSnapshot(
                ProjectRoot: session.ProjectRoot,
                Status: DebugSessionStatus.Running,
                AdapterId: session.Spec.Id));
        }
    }

    private async Task HandleTerminatedAsync(ActiveSession session)
    {
        if (!session.MarkTerminated()) return;
        _sessions.TryRemove(new KeyValuePair<string, ActiveSession>(session.ProjectRoot, session));
        await session.DisposeAsync().ConfigureAwait(false);
        _breakpoints.ResetVerification(session.ProjectRoot);
        var current = GetSnapshot(session.ProjectRoot);
        if (current.Status != DebugSessionStatus.Error)
        {
            PublishSnapshot(new DebugSessionSnapshot(
                session.ProjectRoot,
                DebugSessionStatus.Terminated,
                AdapterId: session.Spec.Id));
        }
    }

    private static async Task<(IReadOnlyList<DapScope> Scopes, IReadOnlyList<DapVariable> Locals)> FetchScopesAndLocalsAsync(
        DapProtocolClient client,
        int frameId,
        CancellationToken cancellationToken)
    {
        var scopes = await client.ScopesAsync(frameId, cancellationToken).ConfigureAwait(false);
        var primaryScope = scopes.FirstOrDefault(s => !s.Expensive && s.VariablesReference > 0)
            ?? scopes.FirstOrDefault(s => s.VariablesReference > 0);
        if (primaryScope is null)
        {
            return (scopes, []);
        }
        var locals = await client.VariablesAsync(primaryScope.VariablesReference, cancellationToken: cancellationToken).ConfigureAwait(false);
        return (scopes, locals);
    }

    private async Task SyncAllProjectBreakpointsAsync(ActiveSession session, CancellationToken cancellationToken)
    {
        var all = _breakpoints.GetForProject(session.ProjectRoot);
        foreach (var (filePath, entries) in all)
        {
            await SyncFileBreakpointsAsync(session, filePath, entries, cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task SyncFileBreakpointsAsync(
        ActiveSession session,
        string filePath,
        IReadOnlyList<BreakpointEntry> entries,
        CancellationToken cancellationToken)
    {
        if (session.IsTerminated || !session.Client.IsConnected) return;
        var sourceBps = entries.Select(e => new DapSourceBreakpoint(e.Line)).ToList();
        var verified = await session.Client.SetBreakpointsAsync(filePath, sourceBps, cancellationToken).ConfigureAwait(false);
        if (entries.Count > 0)
        {
            _breakpoints.UpdateVerification(session.ProjectRoot, filePath, verified);
        }
    }

    private void OnBreakpointsChanged(object? sender, BreakpointsChangedEventArgs e)
    {
        if (e.IsVerificationUpdate || string.IsNullOrWhiteSpace(e.FilePath)) return;
        if (!_sessions.TryGetValue(e.ProjectRoot, out var session) || session.IsTerminated) return;
        _ = Task.Run(async () =>
        {
            try
            {
                await SyncFileBreakpointsAsync(session, e.FilePath, e.FileBreakpoints, CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception)
            {
                // Best-effort live sync during teardown races.
            }
        });
    }

    private void OnSettingsChanged(object? sender, EventArgs e)
    {
        if (!_settings.Current.Experiments.Debugger)
        {
            StopAll();
        }
    }

    private void JumpToFrame(DapStackFrame frame)
    {
        if (_opener is null || string.IsNullOrWhiteSpace(frame.Source?.Path) || frame.Line < 1) return;
        var path = frame.Source.Path;
        var line = frame.Line;
        var col = frame.Column >= 1 ? frame.Column : (int?)null;
        _ui.Post(() => _opener.OpenFile(path, line, col));
    }

    private bool TryGetSession(string projectRoot, out ActiveSession session, out string rootKey)
    {
        rootKey = string.IsNullOrWhiteSpace(projectRoot) ? "" : BreakpointStore.NormalizePath(projectRoot);
        if (rootKey.Length > 0 && _sessions.TryGetValue(rootKey, out var found) && !found.IsTerminated)
        {
            session = found;
            return true;
        }
        session = null!;
        return false;
    }

    private int ResolveActiveThreadId(string rootKey)
    {
        var snap = GetSnapshot(rootKey);
        return snap.PausedThreadId ?? snap.SafeThreads.FirstOrDefault()?.Id ?? 1;
    }

    private DebugSessionSnapshot PublishSnapshot(DebugSessionSnapshot snapshot)
    {
        _snapshots[snapshot.ProjectRoot] = snapshot;
        StateChanged?.Invoke(this, new DebugSessionStateChangedEventArgs(snapshot.ProjectRoot, snapshot));
        return snapshot;
    }

    private void EmitOutput(string projectRoot, string category, string text)
    {
        if (string.IsNullOrEmpty(text)) return;
        OutputReceived?.Invoke(this, new DebugOutputEventArgs(projectRoot, category, text));
    }

    private async Task<string?> GetSearchPathAsync(CancellationToken cancellationToken = default)
    {
        var env = await _loginEnvironment.GetAsync(cancellationToken).ConfigureAwait(false);
        var path = env.TryGetValue("PATH", out var login) && login.Length > 0 ? login : Environment.GetEnvironmentVariable("PATH");
        var entries = (path ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries).ToList();
        var comparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        foreach (var extra in ExtraBinDirectories())
        {
            if (!entries.Contains(extra, comparer)) entries.Add(extra);
        }
        return entries.Count == 0 ? null : string.Join(Path.PathSeparator, entries);
    }

    private static IEnumerable<string> ExtraBinDirectories()
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (!string.IsNullOrEmpty(home))
        {
            yield return Path.Combine(home, ".dotnet", "tools");
            if (!OperatingSystem.IsWindows())
            {
                yield return Path.Combine(home, ".local", "bin");
            }
            else
            {
                yield return Path.Combine(home, "scoop", "shims");
            }
        }
        if (OperatingSystem.IsMacOS())
        {
            yield return "/opt/homebrew/bin";
            yield return "/usr/local/bin";
        }
        else if (OperatingSystem.IsLinux())
        {
            yield return "/usr/local/bin";
        }
    }

    private static Task<IDebugAdapterConnection> LaunchProcessAdapterAsync(
        DebugAdapterLaunchContext context,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var workingDir = !string.IsNullOrWhiteSpace(context.Config.Cwd) && Directory.Exists(context.Config.Cwd)
            ? context.Config.Cwd
            : (Directory.Exists(context.Config.ProjectRoot) ? context.Config.ProjectRoot : Path.GetTempPath());

        var start = new ProcessStartInfo(context.ExecutablePath)
        {
            WorkingDirectory = workingDir,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (var arg in context.Spec.Arguments) start.ArgumentList.Add(arg);
        foreach (var (k, v) in context.Environment) start.Environment[k] = v;
        if (context.SearchPath is not null) start.Environment["PATH"] = context.SearchPath;

        var process = Process.Start(start)
            ?? throw new InvalidOperationException($"Failed to launch debug adapter '{context.ExecutablePath}'.");
        process.BeginErrorReadLine();
        return Task.FromResult<IDebugAdapterConnection>(new ProcessAdapterConnection(process));
    }

    private static async Task<int> RunBuildProcessAsync(
        string commandLine,
        string workingDirectory,
        IReadOnlyDictionary<string, string> environment,
        Action<string, string> onOutput,
        CancellationToken cancellationToken)
    {
        var tokens = SplitCommandLine(commandLine);
        if (tokens.Count == 0) return 0;

        var start = new ProcessStartInfo(tokens[0])
        {
            WorkingDirectory = Directory.Exists(workingDirectory) ? workingDirectory : Path.GetTempPath(),
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        for (var i = 1; i < tokens.Count; i++) start.ArgumentList.Add(tokens[i]);
        foreach (var (k, v) in environment) start.Environment[k] = v;

        using var process = Process.Start(start)
            ?? throw new InvalidOperationException($"Failed to start build command '{tokens[0]}'.");
        process.OutputDataReceived += (_, e) => { if (e.Data is not null) onOutput("stdout", e.Data + "\n"); };
        process.ErrorDataReceived += (_, e) => { if (e.Data is not null) onOutput("stderr", e.Data + "\n"); };
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
        await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
        return process.ExitCode;
    }

    internal static IReadOnlyList<string> SplitCommandLine(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return [];
        var tokens = new List<string>();
        var current = new System.Text.StringBuilder();
        var quote = '\0';
        for (var i = 0; i < raw.Length; i++)
        {
            var ch = raw[i];
            if (quote != '\0')
            {
                if (ch == quote)
                {
                    quote = '\0';
                }
                else if (ch == '\\' && quote == '"' && i + 1 < raw.Length && (raw[i + 1] == '"' || raw[i + 1] == '\\'))
                {
                    current.Append(raw[++i]);
                }
                else
                {
                    current.Append(ch);
                }
            }
            else if (ch is '"' or '\'')
            {
                quote = ch;
            }
            else if (char.IsWhiteSpace(ch))
            {
                if (current.Length > 0)
                {
                    tokens.Add(current.ToString());
                    current.Clear();
                }
            }
            else
            {
                current.Append(ch);
            }
        }
        if (current.Length > 0) tokens.Add(current.ToString());
        return tokens;
    }

    private sealed class ProcessAdapterConnection(Process process) : IDebugAdapterConnection
    {
        private int _disposed;

        public Stream Input => process.StandardOutput.BaseStream;
        public Stream Output => process.StandardInput.BaseStream;
        public bool LeaveStreamsOpen => true;

        public void Kill()
        {
            try { if (!process.HasExited) process.Kill(entireProcessTree: true); } catch (Exception) { }
        }

        public ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return ValueTask.CompletedTask;
            Kill();
            try { process.Dispose(); } catch (Exception) { }
            return ValueTask.CompletedTask;
        }
    }

    private sealed class ActiveSession(
        string projectRoot,
        DebugAdapterSpec spec,
        IDebugAdapterConnection connection,
        DapProtocolClient client) : IAsyncDisposable
    {
        private int _terminated;
        private int _disposed;

        public string ProjectRoot { get; } = projectRoot;
        public DebugAdapterSpec Spec { get; } = spec;
        public DapProtocolClient Client { get; } = client;
        public DapCapabilities Capabilities { get; set; } = new();
        public bool IsTerminated => Volatile.Read(ref _terminated) != 0;

        public bool MarkTerminated() => Interlocked.Exchange(ref _terminated, 1) == 0;

        public async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            try { await Client.DisposeAsync().ConfigureAwait(false); } catch (Exception) { }
            try { await connection.DisposeAsync().ConfigureAwait(false); } catch (Exception) { }
        }
    }
}
