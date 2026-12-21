using Octopus.Acp.Process;
using Octopus.Acp.Protocol;
using Octopus.Agents;
using Octopus.Agents.Mcp;
using Octopus.Core.Agents;
using Octopus.Core.Bots;
using Octopus.Storage;

namespace Octopus.App.AgentGui.Live;

/// <summary>Parameters used to launch or attach an <see cref="IAwAgentTransport"/> session.</summary>
public sealed record AwAgentTransportStartRequest(
    string AgentId,
    string WorkingDirectory,
    string? ResumeSessionId = null,
    string PermissionMode = "default",
    string? InitialModelId = null,
    string? InitialEffortId = null,
    IReadOnlyList<string>? AdditionalDirectories = null,
    IReadOnlyDictionary<string, string>? AccountEnvironment = null,
    IReadOnlyList<string>? UnsetEnvironment = null,
    IReadOnlyDictionary<string, string>? LaunchEnvironment = null,
    IReadOnlyList<AcpMcpServerConfig>? McpServers = null);

/// <summary>
/// Injectable agent conversation transport consumed by <see cref="AwAcpSessionController"/>.
/// Production sessions use <see cref="AwAcpAgentTransport"/> backed by real <c>Octopus.Acp</c> subprocesses or
/// remote endpoints; headless tests inject in-memory fake transports.
/// </summary>
public interface IAwAgentTransport : IAsyncDisposable
{
    event Action<AcpRuntimeEvent>? EventReceived;

    bool IsConnected { get; }

    string? SessionId { get; }

    int ProtocolVersion { get; }

    string SourceLabel { get; }

    AcpSessionModeState? Modes { get; }

    AcpSessionModelState? Models { get; }

    IReadOnlyList<AcpSessionConfigOption> ConfigOptions { get; }

    IReadOnlyList<AcpAvailableCommand> AvailableCommands { get; }

    AcpInitializeResult? Initialized => null;

    IReadOnlyDictionary<string, string>? LaunchEnvironment => null;

    Task<AcpSessionListResult> ListSessionsAsync(
        string? workingDirectory = null,
        string? cursor = null,
        CancellationToken cancellationToken = default) =>
        Task.FromResult(new AcpSessionListResult());

    Task<AcpSessionStartResult> ForkSessionAsync(
        string? workingDirectory = null,
        string? cursorId = null,
        CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("ACP session/fork is not supported by this transport.");

    Task<AcpSessionStartResult> StartAsync(
        AwAgentTransportStartRequest request,
        AcpSessionCallbacks callbacks,
        CancellationToken cancellationToken = default);

    Task<AcpPromptResult> PromptAsync(
        string text,
        IReadOnlyList<AcpPromptAttachment>? attachments = null,
        Action? onPromptWritten = null,
        CancellationToken cancellationToken = default);

    Task CancelAsync(CancellationToken cancellationToken = default);

    Task SetModeAsync(string modeId, CancellationToken cancellationToken = default);

    Task SetModelAsync(string modelId, CancellationToken cancellationToken = default);

    Task SetConfigOptionAsync(string configId, string value, CancellationToken cancellationToken = default);

    Task SetBooleanConfigOptionAsync(string configId, bool value, CancellationToken cancellationToken = default);
}

/// <summary>Creates fresh <see cref="IAwAgentTransport"/> instances when starting or switching agents.</summary>
public interface IAwAgentTransportFactory
{
    IAwAgentTransport Create(string agentId);
}

/// <summary>
/// Production <see cref="IAwAgentTransportFactory"/> backed by <see cref="AcpLaunchResolver"/>,
/// <see cref="IAcpSessionFactory"/>, <see cref="IAgentCatalog"/>, <see cref="IAgentScanner"/>, and <see cref="ISettingsStore"/>.
/// </summary>
public sealed class AwAcpAgentTransportFactory : IAwAgentTransportFactory
{
    private readonly IAgentCatalog _catalog;
    private readonly IAgentScanner _scanner;
    private readonly ISettingsStore _settings;
    private readonly AcpLaunchResolver _launchResolver;
    private readonly IAcpSessionFactory _sessionFactory;
    private readonly Func<string, string, IReadOnlyList<AcpMcpServerConfig>>? _mcpServerResolver;
    private readonly Func<IReadOnlyList<AcpMcpServerConfig>>? _extraMcpServersProvider;

    public AwAcpAgentTransportFactory(
        IAgentCatalog catalog,
        IAgentScanner scanner,
        ISettingsStore settings,
        AcpLaunchResolver launchResolver,
        IAcpSessionFactory sessionFactory,
        Func<string, string, IReadOnlyList<AcpMcpServerConfig>>? mcpServerResolver = null,
        Func<IReadOnlyList<AcpMcpServerConfig>>? extraMcpServersProvider = null)
    {
        _catalog = catalog ?? throw new ArgumentNullException(nameof(catalog));
        _scanner = scanner ?? throw new ArgumentNullException(nameof(scanner));
        _settings = settings ?? throw new ArgumentNullException(nameof(settings));
        _launchResolver = launchResolver ?? throw new ArgumentNullException(nameof(launchResolver));
        _sessionFactory = sessionFactory ?? throw new ArgumentNullException(nameof(sessionFactory));
        _mcpServerResolver = mcpServerResolver;
        _extraMcpServersProvider = extraMcpServersProvider;
    }

    /// <summary>Optional provider of additional session-scoped MCP server configs (e.g. <c>octopus-bot</c>).</summary>
    public Func<IReadOnlyList<AcpMcpServerConfig>>? ExtraMcpServersProvider { get; set; }

    public IAwAgentTransport Create(string agentId) =>
        new AwAcpAgentTransport(
            _catalog,
            _scanner,
            _settings,
            _launchResolver,
            _sessionFactory,
            _mcpServerResolver,
            ExtraMcpServersProvider ?? _extraMcpServersProvider);
}

/// <summary>
/// Default production <see cref="IAwAgentTransport"/> implementation wrapping real <c>Octopus.Acp</c>
/// (<see cref="AcpLaunchResolver"/> + <see cref="IAcpSessionFactory"/> / <see cref="IAcpSession"/>).
/// </summary>
public sealed class AwAcpAgentTransport : IAwAgentTransport
{
    private readonly IAgentCatalog? _catalog;
    private readonly IAgentScanner? _scanner;
    private readonly ISettingsStore? _settings;
    private readonly AcpLaunchResolver? _launchResolver;
    private readonly IAcpSessionFactory? _sessionFactory;
    private readonly Func<string, string, IReadOnlyList<AcpMcpServerConfig>>? _mcpServerResolver;
    private readonly Func<IReadOnlyList<AcpMcpServerConfig>>? _extraMcpServersProvider;
    private readonly Func<AwAgentTransportStartRequest, AcpSessionCallbacks, CancellationToken, Task<IAcpSession>>? _customSessionFactory;

    private IAcpSession? _session;
    private Action<AcpRuntimeEvent>? _eventForwarder;
    private IReadOnlyDictionary<string, string>? _launchEnvironment;
    private bool _disposed;

    public AwAcpAgentTransport(
        IAgentCatalog catalog,
        IAgentScanner scanner,
        ISettingsStore settings,
        AcpLaunchResolver launchResolver,
        IAcpSessionFactory sessionFactory,
        Func<string, string, IReadOnlyList<AcpMcpServerConfig>>? mcpServerResolver = null,
        Func<IReadOnlyList<AcpMcpServerConfig>>? extraMcpServersProvider = null)
    {
        _catalog = catalog ?? throw new ArgumentNullException(nameof(catalog));
        _scanner = scanner ?? throw new ArgumentNullException(nameof(scanner));
        _settings = settings ?? throw new ArgumentNullException(nameof(settings));
        _launchResolver = launchResolver ?? throw new ArgumentNullException(nameof(launchResolver));
        _sessionFactory = sessionFactory ?? throw new ArgumentNullException(nameof(sessionFactory));
        _mcpServerResolver = mcpServerResolver;
        _extraMcpServersProvider = extraMcpServersProvider;
    }

    /// <summary>Optional provider of additional MCP servers merged alongside user/team/collab servers.</summary>
    public Func<IReadOnlyList<AcpMcpServerConfig>>? ExtraMcpServersProvider { get; set; }

    /// <summary>Wraps a pre-configured or custom-created <see cref="IAcpSession"/> directly.</summary>
    public AwAcpAgentTransport(Func<AwAgentTransportStartRequest, AcpSessionCallbacks, CancellationToken, Task<IAcpSession>> sessionFactory)
    {
        _customSessionFactory = sessionFactory ?? throw new ArgumentNullException(nameof(sessionFactory));
    }

    public event Action<AcpRuntimeEvent>? EventReceived;

    public bool IsConnected => _session?.IsConnected ?? false;

    public string? SessionId => _session?.SessionId;

    public int ProtocolVersion => _session?.Initialized?.ProtocolVersion ?? AcpProtocolConstants.DefaultPreferredProtocolVersion;

    public string SourceLabel => _session?.SourceLabel ?? string.Empty;

    public AcpSessionModeState? Modes => _session?.Modes;

    public AcpSessionModelState? Models => _session?.Models;

    public IReadOnlyList<AcpSessionConfigOption> ConfigOptions => _session?.ConfigOptions ?? [];

    public IReadOnlyList<AcpAvailableCommand> AvailableCommands => _session?.AvailableCommands ?? [];

    public AcpInitializeResult? Initialized => _session?.Initialized;

    public IReadOnlyDictionary<string, string>? LaunchEnvironment => _launchEnvironment;

    public Task<AcpSessionListResult> ListSessionsAsync(
        string? workingDirectory = null,
        string? cursor = null,
        CancellationToken cancellationToken = default) =>
        _session?.ListSessionsAsync(workingDirectory, cursor, cancellationToken)
        ?? Task.FromResult(new AcpSessionListResult());

    public Task<AcpSessionStartResult> ForkSessionAsync(
        string? workingDirectory = null,
        string? cursorId = null,
        CancellationToken cancellationToken = default) =>
        RequireSession().ForkSessionAsync(workingDirectory, cursorId, cancellationToken);

    public async Task<AcpSessionStartResult> StartAsync(
        AwAgentTransportStartRequest request,
        AcpSessionCallbacks callbacks,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(callbacks);

        await DisposeCurrentSessionAsync().ConfigureAwait(false);

        var effectiveCallbacks = ApplyResolvedMcpServers(request, callbacks);

        IAcpSession session;
        if (_customSessionFactory is not null)
        {
            session = await _customSessionFactory(request, effectiveCallbacks, cancellationToken).ConfigureAwait(false);
        }
        else if (_catalog is { } catalog
            && _scanner is { } scanner
            && _settings is { } settings
            && _launchResolver is { } launchResolver
            && _sessionFactory is { } sessionFactory)
        {
            var definition = catalog.Find(request.AgentId)
                ?? throw new InvalidOperationException($"Unknown agent '{request.AgentId}'.");
            var installation = scanner.Find(definition.Id);
            if (installation is null && scanner.Current.Installations.Count == 0)
            {
                await scanner.LoadCacheAsync(cancellationToken).ConfigureAwait(false);
                installation = scanner.Find(definition.Id);
            }

            var normalizedPermission = NormalizePermissionModeForResolver(request.PermissionMode);
            var plan = await launchResolver.ResolveAsync(
                definition,
                installation,
                settings.Current.Agents,
                request.WorkingDirectory,
                normalizedPermission,
                accountEnv: request.AccountEnvironment,
                unsetEnv: request.UnsetEnvironment,
                cancellationToken: cancellationToken,
                launchEnv: request.LaunchEnvironment,
                initialModelId: request.InitialModelId,
                initialEffortId: request.InitialEffortId).ConfigureAwait(false);

            _launchEnvironment = plan.Environment;
            session = sessionFactory.Create(plan, effectiveCallbacks);
        }
        else
        {
            throw new InvalidOperationException("ACP transport is not configured with a session factory.");
        }

        void Forward(AcpRuntimeEvent evt) => EventReceived?.Invoke(evt);
        session.EventReceived += Forward;
        _eventForwarder = Forward;
        _session = session;

        try
        {
            return await session.StartAsync(
                request.WorkingDirectory,
                request.AdditionalDirectories,
                request.ResumeSessionId,
                cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            await DisposeCurrentSessionAsync().ConfigureAwait(false);
            throw;
        }
    }

    public Task<AcpPromptResult> PromptAsync(
        string text,
        IReadOnlyList<AcpPromptAttachment>? attachments = null,
        Action? onPromptWritten = null,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var session = RequireSession();
        return session.PromptWithSubmissionCallbackAsync(text, attachments, onPromptWritten, cancellationToken);
    }

    public Task CancelAsync(CancellationToken cancellationToken = default) =>
        _session?.CancelAsync() ?? Task.CompletedTask;

    public Task SetModeAsync(string modeId, CancellationToken cancellationToken = default) =>
        RequireSession().SetModeAsync(modeId, cancellationToken);

    public Task SetModelAsync(string modelId, CancellationToken cancellationToken = default) =>
        RequireSession().SetModelAsync(modelId, cancellationToken);

    public Task SetConfigOptionAsync(string configId, string value, CancellationToken cancellationToken = default) =>
        RequireSession().SetConfigOptionAsync(configId, value, cancellationToken);

    public Task SetBooleanConfigOptionAsync(string configId, bool value, CancellationToken cancellationToken = default) =>
        RequireSession().SetBooleanConfigOptionAsync(configId, value, cancellationToken);

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        await DisposeCurrentSessionAsync().ConfigureAwait(false);
    }

    private IAcpSession RequireSession() =>
        _session ?? throw new InvalidOperationException("ACP transport session has not been started.");

    private async Task DisposeCurrentSessionAsync()
    {
        _launchEnvironment = null;
        var session = Interlocked.Exchange(ref _session, null);
        var forwarder = Interlocked.Exchange(ref _eventForwarder, null);
        if (session is null)
        {
            return;
        }

        if (forwarder is not null)
        {
            session.EventReceived -= forwarder;
        }

        await session.DisposeAsync().ConfigureAwait(false);
    }

    private AcpSessionCallbacks ApplyResolvedMcpServers(
        AwAgentTransportStartRequest request,
        AcpSessionCallbacks callbacks)
    {
        var merged = new List<AcpMcpServerConfig>();
        var indexByName = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

        void AddRange(IReadOnlyList<AcpMcpServerConfig>? list)
        {
            if (list is null || list.Count == 0)
            {
                return;
            }

            foreach (var cfg in list)
            {
                if (cfg is null || !cfg.Enabled || string.IsNullOrWhiteSpace(cfg.Name))
                {
                    continue;
                }

                var key = BotCatalog.NormalizeMcpServerName(cfg.Name);
                if (string.IsNullOrWhiteSpace(key))
                {
                    continue;
                }

                if (indexByName.TryGetValue(key, out var existingIdx))
                {
                    merged[existingIdx] = cfg;
                }
                else
                {
                    indexByName[key] = merged.Count;
                    merged.Add(cfg);
                }
            }
        }

        if (_settings is { Current.Agents: { } agentSettings })
        {
            var legacy = McpConfigInjector.FilterLegacyAcpServers(agentSettings.AcpMcpServers, sessionMcpNames: null);
            var user = new McpConfigInjector().ResolveForAgent(
                agentSettings.McpServers,
                request.AgentId,
                request.WorkingDirectory);
            AddRange(legacy);
            AddRange(user);
        }

        if (_mcpServerResolver is not null)
        {
            AddRange(_mcpServerResolver(request.AgentId, request.WorkingDirectory));
        }

        var extraProvider = ExtraMcpServersProvider ?? _extraMcpServersProvider;
        if (extraProvider is not null)
        {
            AddRange(extraProvider());
        }

        AddRange(request.McpServers);
        AddRange(callbacks.McpServers);

        if (merged.Count == 0 && callbacks.McpServers.Count == 0)
        {
            return callbacks;
        }

        return new AcpSessionCallbacks
        {
            PreferredProtocolVersion = callbacks.PreferredProtocolVersion,
            EnableFormElicitation = callbacks.EnableFormElicitation,
            EnableUrlElicitation = callbacks.EnableUrlElicitation,
            EnablePromptSuggestions = callbacks.EnablePromptSuggestions,
            EnableClientFileSystem = callbacks.EnableClientFileSystem,
            EnableClientTerminal = callbacks.EnableClientTerminal,
            EnableTerminalAuth = callbacks.EnableTerminalAuth,
            EnableWireLogging = callbacks.EnableWireLogging,
            OnWireLog = callbacks.OnWireLog,
            McpServers = merged,
            AllowedFileSystemRoots = callbacks.AllowedFileSystemRoots,
            TryReadUnsavedBuffer = callbacks.TryReadUnsavedBuffer,
            OnFileWritten = callbacks.OnFileWritten,
            GetActivePermissionMode = callbacks.GetActivePermissionMode,
            AutoApproveToolCall = callbacks.AutoApproveToolCall,
            OnPermissionRequest = callbacks.OnPermissionRequest,
            OnQuestionRequest = callbacks.OnQuestionRequest,
            OnFormElicitationRequest = callbacks.OnFormElicitationRequest,
            OnUrlElicitationRequest = callbacks.OnUrlElicitationRequest,
        };
    }

    private static string NormalizePermissionModeForResolver(string? permissionMode) =>
        permissionMode?.Trim() switch
        {
            "bypassPermissions" or "full" => PermissionModes.Full,
            "acceptEdits" => PermissionModes.AcceptEdits,
            "dontAsk" => PermissionModes.DontAsk,
            "plan" => PermissionModes.Plan,
            "auto" => PermissionModes.Auto,
            _ => PermissionModes.Default,
        };
}
