using System.Collections.Concurrent;
using System.Diagnostics;
using AwA.Arc;
using AwA.Arc.Editor.Lsp;
using Octopus.App.Platform;
using Octopus.Platform;
using Octopus.Storage;

namespace Octopus.App.Files.Live;

/// <summary>Descriptor for a stdio Language Server executable managed by <see cref="AwLspHostBridge"/>.</summary>
public sealed record AwLspServerSpec(
    string Id,
    string DisplayName,
    IReadOnlyList<string> LanguageIds,
    string Executable,
    IReadOnlyList<string> Arguments);

/// <summary>Composite lifecycle key identifying one shared <see cref="LanguageClient"/> instance.</summary>
public readonly record struct AwLspServerKey(string HostKey, string ServerId, string WorkspaceRoot);

/// <summary>Launch parameters passed to custom or stdio LSP transport launchers.</summary>
public sealed record AwLspServerLaunchRequest(
    AwLspServerKey Key,
    AwLspServerSpec Spec,
    string ExecutablePath,
    Uri RootUri);

/// <summary>Bi-directional JSON-RPC transport streams backing a running <see cref="LanguageClient"/>.</summary>
public sealed class AwLspTransportSession : IAsyncDisposable, IDisposable
{
    private readonly Func<ValueTask>? _onDispose;
    private int _disposed;

    public AwLspTransportSession(Stream input, Stream output, Func<ValueTask>? onDispose = null)
    {
        Input = input ?? throw new ArgumentNullException(nameof(input));
        Output = output ?? throw new ArgumentNullException(nameof(output));
        _onDispose = onDispose;
    }

    /// <summary>Server stdout -> client reader stream.</summary>
    public Stream Input { get; }

    /// <summary>Client writer -> server stdin stream.</summary>
    public Stream Output { get; }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        if (_onDispose is not null)
        {
            _ = _onDispose().AsTask();
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        if (_onDispose is not null)
        {
            await _onDispose().ConfigureAwait(false);
        }
    }
}

/// <summary>Snapshot of diagnostics published for a single document URI.</summary>
public sealed record AwLspDiagnosticsSnapshot(
    Uri DocumentUri,
    IReadOnlyList<LanguageClientDiagnostic> Diagnostics,
    int ErrorCount,
    int WarningCount);

/// <summary>
/// Active attachment between a <see cref="CodeEditor"/> / <see cref="EditorDocument"/> / <see cref="AwFileTabState"/>
/// and a ref-counted shared <see cref="LanguageClient"/>. Disposing detaches the document and schedules idle shutdown
/// once the last consumer of that server detaches.
/// </summary>
public sealed class AwLspAttachmentHandle : IDisposable
{
    private readonly IDisposable _innerBinding;
    private readonly Action _onDispose;
    private int _disposed;

    internal AwLspAttachmentHandle(
        AwLspServerKey serverKey,
        LanguageClient client,
        Uri documentUri,
        string languageId,
        IDisposable innerBinding,
        Action onDispose,
        ILspDocumentBinding? documentBinding = null)
    {
        ServerKey = serverKey;
        Client = client;
        DocumentUri = documentUri;
        LanguageId = languageId;
        _innerBinding = innerBinding;
        _onDispose = onDispose;
        DocumentBinding = documentBinding;
    }

    public AwLspServerKey ServerKey { get; }

    public LanguageClient Client { get; }

    public Uri DocumentUri { get; }

    public string LanguageId { get; }

    public ILspDocumentBinding? DocumentBinding { get; }

    public bool IsDisposed => Volatile.Read(ref _disposed) != 0;

    public void NotifyDidSave(string? savedText = null) => DocumentBinding?.NotifyDidSave(savedText);

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        try
        {
            _innerBinding.Dispose();
        }
        finally
        {
            _onDispose();
        }
    }
}

/// <summary>
/// <see cref="SynchronizationContext"/> backed by <see cref="AwUiDispatcher"/> so <see cref="LanguageClient"/>
/// callbacks (<c>publishDiagnostics</c>, <c>semanticTokens/refresh</c>, <c>workspace/applyEdit</c>, <c>Disconnected</c>)
/// always execute on the AwAUI UI thread even when started from a ThreadPool thread (#401).
/// </summary>
public sealed class AwDispatcherSynchronizationContext : SynchronizationContext
{
    private readonly AwUiDispatcher _dispatcher;

    public AwDispatcherSynchronizationContext(AwUiDispatcher dispatcher)
    {
        _dispatcher = dispatcher ?? throw new ArgumentNullException(nameof(dispatcher));
    }

    public override void Post(SendOrPostCallback d, object? state)
    {
        ArgumentNullException.ThrowIfNull(d);
        _dispatcher.Post(() => d(state));
    }

    public override void Send(SendOrPostCallback d, object? state)
    {
        ArgumentNullException.ThrowIfNull(d);
        if (_dispatcher.CheckAccess())
        {
            d(state);
            return;
        }

        _dispatcher.InvokeAsync(() => d(state)).GetAwaiter().GetResult();
    }

    public override SynchronizationContext CreateCopy() => new AwDispatcherSynchronizationContext(_dispatcher);
}

/// <summary>
/// Live LSP host bridge managing per-(host, language-server, workspace) <see cref="LanguageClient"/> lifecycles,
/// document/editor attachment via <see cref="CodeEditorLanguageClientExtensions.AttachLanguageClient(CodeEditor, LanguageClient, Uri, string?)"/>,
/// UI <see cref="SynchronizationContext"/> capture (#401), document URI alignment, and diagnostics synchronization.
/// </summary>
public sealed class AwLspHostBridge : IAsyncDisposable, IDisposable
{
    public static readonly TimeSpan DefaultIdleShutdownDelay = TimeSpan.FromSeconds(45);
    public static readonly TimeSpan DefaultStartTimeout = TimeSpan.FromSeconds(10);

    /// <summary>Built-in stdio language server catalog matching Octopus Desktop.</summary>
    public static IReadOnlyList<AwLspServerSpec> DefaultCatalog { get; } =
    [
        new("csharp-ls", "C# (csharp-ls)", ["csharp"], "csharp-ls", []),
        new("typescript-language-server", "TypeScript / JavaScript", ["typescript", "javascript"], "typescript-language-server", ["--stdio"]),
        new("pyright", "Python (pyright)", ["python"], "pyright-langserver", ["--stdio"]),
        new("pylsp", "Python (pylsp)", ["python"], "pylsp", []),
        new("rust-analyzer", "Rust (rust-analyzer)", ["rust"], "rust-analyzer", []),
        new("gopls", "Go (gopls)", ["go"], "gopls", []),
        new("clangd", "C / C++ (clangd)", ["c", "cpp", "objective-c"], "clangd", []),
        new("vscode-json-language-server", "JSON", ["json"], "vscode-json-language-server", ["--stdio"]),
        new("vscode-css-language-server", "CSS / SCSS / Less", ["css", "scss", "less"], "vscode-css-language-server", ["--stdio"]),
        new("vscode-html-language-server", "HTML", ["html"], "vscode-html-language-server", ["--stdio"]),
        new("yaml-language-server", "YAML", ["yaml"], "yaml-language-server", ["--stdio"]),
        new("bash-language-server", "Shell (bash-language-server)", ["shell"], "bash-language-server", ["start"]),
    ];

    private readonly ISettingsStore? _settings;
    private readonly IExecutableLocator? _locator;
    private readonly ILoginEnvironment? _loginEnvironment;
    private readonly AwUiDispatcher? _dispatcher;
    private readonly SynchronizationContext? _explicitSyncContext;
    private readonly IReadOnlyList<AwLspServerSpec> _catalog;
    private readonly Func<AwLspServerLaunchRequest, CancellationToken, Task<AwLspTransportSession?>>? _transportFactory;
    private readonly TimeSpan _idleShutdownDelay;
    private readonly TimeSpan _startTimeout;
    private readonly ConcurrentDictionary<AwLspServerKey, Lazy<Task<ManagedServer?>>> _servers = new();
    private readonly ConcurrentDictionary<string, AwLspDiagnosticsSnapshot> _diagnosticsByUri = new(StringComparer.Ordinal);
    private int _disposed;

    public AwLspHostBridge(
        ISettingsStore? settings = null,
        IExecutableLocator? locator = null,
        ILoginEnvironment? loginEnvironment = null,
        AwUiDispatcher? dispatcher = null,
        SynchronizationContext? synchronizationContext = null,
        IReadOnlyList<AwLspServerSpec>? catalog = null,
        Func<AwLspServerLaunchRequest, CancellationToken, Task<AwLspTransportSession?>>? transportFactory = null,
        TimeSpan? idleShutdownDelay = null,
        TimeSpan? startTimeout = null)
    {
        _settings = settings;
        _locator = locator;
        _loginEnvironment = loginEnvironment;
        _dispatcher = dispatcher;
        _explicitSyncContext = synchronizationContext;
        _catalog = catalog ?? DefaultCatalog;
        _transportFactory = transportFactory;
        _idleShutdownDelay = idleShutdownDelay ?? DefaultIdleShutdownDelay;
        _startTimeout = startTimeout ?? DefaultStartTimeout;

        _settings?.Changed += OnSettingsChanged;
    }

    public int RunningServerCount => _servers.Count;

    public int TotalErrorCount => _diagnosticsByUri.Values.Sum(static d => d.ErrorCount);

    public int TotalWarningCount => _diagnosticsByUri.Values.Sum(static d => d.WarningCount);

    /// <summary>Raised whenever a managed <see cref="LanguageClient"/> publishes updated diagnostics for a document.</summary>
    public event EventHandler<AwLspDiagnosticsSnapshot>? DiagnosticsChanged;

    /// <summary>Returns the currently cached diagnostics for <paramref name="documentUri"/>.</summary>
    public IReadOnlyList<LanguageClientDiagnostic> GetDiagnostics(Uri documentUri)
    {
        ArgumentNullException.ThrowIfNull(documentUri);
        return _diagnosticsByUri.TryGetValue(documentUri.AbsoluteUri, out var snapshot)
            ? snapshot.Diagnostics
            : [];
    }

    /// <summary>Returns all currently cached document diagnostics across running language servers.</summary>
    public IReadOnlyList<AwLspDiagnosticsSnapshot> GetAllDiagnostics() => [.. _diagnosticsByUri.Values];

    /// <summary>Finds all configured server specs supporting <paramref name="languageId"/>.</summary>
    public IReadOnlyList<AwLspServerSpec> FindSpecsForLanguage(string languageId)
    {
        if (string.IsNullOrWhiteSpace(languageId))
        {
            return [];
        }

        return [.. _catalog.Where(s => s.LanguageIds.Contains(languageId, StringComparer.OrdinalIgnoreCase))];
    }

    /// <summary>
    /// Attaches a live <see cref="CodeEditor"/> to a shared <see cref="LanguageClient"/> for the given
    /// <paramref name="languageId"/> and <paramref name="workspaceRoot"/> using
    /// <see cref="CodeEditorLanguageClientExtensions.AttachLanguageClient(CodeEditor, LanguageClient, Uri, string?)"/>.
    /// </summary>
    public async Task<AwLspAttachmentHandle?> AttachEditorAsync(
        CodeEditor editor,
        string filePath,
        string languageId,
        string? workspaceRoot = null,
        string hostKey = "local",
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(editor);
        if (!CanAttach(filePath, languageId))
        {
            return null;
        }

        var acquired = await AcquireServerAsync(filePath, languageId, workspaceRoot, hostKey, cancellationToken).ConfigureAwait(false);
        if (acquired is null)
        {
            return null;
        }

        var (server, docUri) = acquired.Value;
        IDisposable binding;
        try
        {
            binding = await InvokeOnUiAsync(
                () => editor.AttachLanguageClient(server.Client, docUri, languageId),
                cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            server.Release();
            throw;
        }

        return new AwLspAttachmentHandle(server.Key, server.Client, docUri, languageId, binding, server.Release);
    }

    /// <summary>
    /// Attaches an <see cref="EditorDocument"/> directly to a shared <see cref="LanguageClient"/> via
    /// <see cref="CodeEditorLanguageClientExtensions.AttachLanguageClient(EditorDocument, LanguageClient, Uri?, string?)"/>.
    /// </summary>
    public async Task<AwLspAttachmentHandle?> AttachDocumentAsync(
        EditorDocument document,
        string filePath,
        string languageId,
        string? workspaceRoot = null,
        string hostKey = "local",
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(document);
        if (!CanAttach(filePath, languageId))
        {
            return null;
        }

        var acquired = await AcquireServerAsync(filePath, languageId, workspaceRoot, hostKey, cancellationToken).ConfigureAwait(false);
        if (acquired is null)
        {
            return null;
        }

        var (server, docUri) = acquired.Value;
        ILspDocumentBinding binding;
        try
        {
            binding = await InvokeOnUiAsync(
                () => document.AttachLanguageClient(server.Client, docUri, languageId),
                cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            server.Release();
            throw;
        }

        return new AwLspAttachmentHandle(server.Key, server.Client, docUri, languageId, binding, server.Release, binding);
    }

    /// <summary>
    /// Acquires a shared <see cref="LanguageClient"/> for <paramref name="tabState"/>, aligns
    /// <see cref="AwFileTabState.LspDocumentUri"/>, sets <see cref="AwFileTabState.LanguageClient"/>,
    /// and optionally attaches immediately to <paramref name="editor"/>.
    /// </summary>
    public async Task<AwLspAttachmentHandle?> AttachFileTabAsync(
        AwFileTabState tabState,
        CodeEditor? editor = null,
        string? workspaceRoot = null,
        string hostKey = "local",
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(tabState);
        var path = tabState.Location.IsRemote && !string.IsNullOrWhiteSpace(tabState.Location.RemotePath)
            ? tabState.Location.RemotePath
            : tabState.Location.FilePath;
        if (!CanAttach(path, tabState.LanguageId))
        {
            return null;
        }

        var resolvedRoot = workspaceRoot ?? tabState.Location.ProjectRoot;
        var acquired = await AcquireServerAsync(path, tabState.LanguageId, resolvedRoot, hostKey, cancellationToken).ConfigureAwait(false);
        if (acquired is null)
        {
            return null;
        }

        var (server, docUri) = acquired.Value;
        IDisposable? editorBinding = null;
        try
        {
            await InvokeOnUiAsync(() =>
            {
                tabState.LspDocumentUri = docUri;
                tabState.LanguageClient = server.Client;
                if (editor is not null)
                {
                    editorBinding = tabState.AttachLanguageClientTo(editor);
                }

                return true;
            }, cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            server.Release();
            throw;
        }

        var cleanup = new CallbackDisposable(() =>
        {
            editorBinding?.Dispose();
            if (ReferenceEquals(tabState.LanguageClient, server.Client))
            {
                tabState.LanguageClient = null;
            }
        });

        return new AwLspAttachmentHandle(server.Key, server.Client, docUri, tabState.LanguageId, cleanup, server.Release);
    }

    /// <summary>Stops and disposes all language servers scoped to <paramref name="workspaceRoot"/>.</summary>
    public async Task StopWorkspaceAsync(string workspaceRoot, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(workspaceRoot))
        {
            return;
        }

        var normalized = NormalizeWorkspaceRoot(workspaceRoot, isRemote: false);
        var keys = _servers.Keys
            .Where(k => string.Equals(k.WorkspaceRoot, normalized, StringComparison.Ordinal)
                || string.Equals(k.WorkspaceRoot, workspaceRoot, StringComparison.Ordinal))
            .ToList();

        foreach (var key in keys)
        {
            await StopServerAsync(key, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>Stops and disposes one specific managed language server.</summary>
    public async Task StopServerAsync(AwLspServerKey key, CancellationToken cancellationToken = default)
    {
        if (!_servers.TryRemove(key, out var entry))
        {
            return;
        }

        if (!entry.IsValueCreated)
        {
            return;
        }

        try
        {
            var server = await entry.Value.WaitAsync(cancellationToken).ConfigureAwait(false);
            if (server is not null)
            {
                await DisposeServerAsync(server).ConfigureAwait(false);
            }
        }
        catch (Exception e) when (e is OperationCanceledException or IOException or InvalidOperationException or ObjectDisposedException)
        {
        }
    }

    /// <summary>Stops and disposes every running language server.</summary>
    public async Task StopAllAsync(CancellationToken cancellationToken = default)
    {
        var keys = _servers.Keys.ToList();
        foreach (var key in keys)
        {
            await StopServerAsync(key, cancellationToken).ConfigureAwait(false);
        }

        _diagnosticsByUri.Clear();
    }

    /// <summary>Builds a normalized <c>file://</c> document URI aligned across local and remote paths (#401).</summary>
    public static Uri BuildDocumentUri(string path, bool isRemote = false)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        if (!isRemote)
        {
            return new Uri(Path.GetFullPath(path));
        }

        var normalized = path.Replace('\\', '/');
        if (!normalized.StartsWith('/'))
        {
            normalized = "/" + normalized;
        }

        var builder = new UriBuilder
        {
            Scheme = Uri.UriSchemeFile,
            Host = string.Empty,
            Path = normalized,
        };
        return builder.Uri;
    }

    /// <summary>Extracts a remote path from a <c>file://</c> LSP resource URI (handling Windows drive prefixes, #401).</summary>
    public static string ExtractRemotePathFromUri(Uri uri)
    {
        ArgumentNullException.ThrowIfNull(uri);
        var path = Uri.UnescapeDataString(uri.AbsolutePath);
        if (uri.IsFile && path.Length >= 3 && path[0] == '/' && char.IsLetter(path[1]) && path[2] == ':')
        {
            return path[1..];
        }

        return path;
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _settings?.Changed -= OnSettingsChanged;

        _ = StopAllAsync();
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _settings?.Changed -= OnSettingsChanged;

        await StopAllAsync().ConfigureAwait(false);
    }

    private bool CanAttach(string filePath, string languageId)
    {
        if (Volatile.Read(ref _disposed) != 0 || string.IsNullOrWhiteSpace(filePath) || string.IsNullOrWhiteSpace(languageId))
        {
            return false;
        }

        if (_settings is not null)
        {
            var experiments = _settings.Current.Experiments;
            if (!experiments.CodeEditor || !experiments.LanguageServer)
            {
                return false;
            }
        }

        return true;
    }

    private async Task<(ManagedServer Server, Uri DocumentUri)?> AcquireServerAsync(
        string filePath,
        string languageId,
        string? workspaceRoot,
        string hostKey,
        CancellationToken cancellationToken)
    {
        var specs = FindSpecsForLanguage(languageId);
        if (specs.Count == 0)
        {
            return null;
        }

        var isRemote = !string.Equals(hostKey, "local", StringComparison.OrdinalIgnoreCase);
        var resolvedSpec = await ResolveSpecAsync(specs, isRemote, cancellationToken).ConfigureAwait(false);
        if (resolvedSpec is null || Volatile.Read(ref _disposed) != 0)
        {
            return null;
        }

        var (spec, executablePath) = resolvedSpec.Value;
        var root = string.IsNullOrWhiteSpace(workspaceRoot)
            ? GetParentDirectory(filePath, isRemote)
            : NormalizeWorkspaceRoot(workspaceRoot, isRemote);
        var key = new AwLspServerKey(hostKey, spec.Id, root);
        var docUri = BuildDocumentUri(filePath, isRemote);
        var rootUri = BuildDocumentUri(root, isRemote);

        for (var attempt = 0; attempt < 2; attempt++)
        {
            var (entry, candidate) = await GetOrStartAsync(
                key,
                () => StartServerAsync(key, spec, executablePath, rootUri, cancellationToken),
                cancellationToken).ConfigureAwait(false);

            if (candidate is null || entry is null)
            {
                return null;
            }

            if (candidate.TryAcquire())
            {
                return (candidate, docUri);
            }

            _servers.TryRemove(new KeyValuePair<AwLspServerKey, Lazy<Task<ManagedServer?>>>(key, entry));
        }

        return null;
    }

    private async Task<(AwLspServerSpec Spec, string ExecutablePath)?> ResolveSpecAsync(
        IReadOnlyList<AwLspServerSpec> candidates,
        bool isRemote,
        CancellationToken cancellationToken)
    {
        if (_transportFactory is not null || isRemote)
        {
            return (candidates[0], candidates[0].Executable);
        }

        if (_locator is null)
        {
            return null;
        }

        string? searchPath = null;
        if (_loginEnvironment is not null)
        {
            try
            {
                var env = await _loginEnvironment.GetAsync(cancellationToken).ConfigureAwait(false);
                env.TryGetValue("PATH", out searchPath);
            }
            catch (Exception e) when (e is IOException or InvalidOperationException)
            {
            }
        }

        foreach (var spec in candidates)
        {
            var found = _locator.FindAll(spec.Executable, searchPath).FirstOrDefault();
            if (!string.IsNullOrWhiteSpace(found))
            {
                return (spec, found);
            }
        }

        return null;
    }

    private async Task<(Lazy<Task<ManagedServer?>>? Entry, ManagedServer? Server)> GetOrStartAsync(
        AwLspServerKey key,
        Func<Task<ManagedServer?>> start,
        CancellationToken cancellationToken)
    {
        var entry = _servers.GetOrAdd(
            key,
            _ => new Lazy<Task<ManagedServer?>>(start, LazyThreadSafetyMode.ExecutionAndPublication));

        ManagedServer? server;
        try
        {
            server = await entry.Value.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            _servers.TryRemove(new KeyValuePair<AwLspServerKey, Lazy<Task<ManagedServer?>>>(key, entry));
            return (null, null);
        }

        if (server is null || !server.Client.IsRunning)
        {
            _servers.TryRemove(new KeyValuePair<AwLspServerKey, Lazy<Task<ManagedServer?>>>(key, entry));
            return (null, null);
        }

        return (entry, server);
    }

    private async Task<ManagedServer?> StartServerAsync(
        AwLspServerKey key,
        AwLspServerSpec spec,
        string executablePath,
        Uri rootUri,
        CancellationToken cancellationToken)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return null;
        }

        var launchRequest = new AwLspServerLaunchRequest(key, spec, executablePath, rootUri);
        var transport = _transportFactory is not null
            ? await _transportFactory(launchRequest, cancellationToken).ConfigureAwait(false)
            : LaunchStdioProcess(launchRequest);

        if (transport is null)
        {
            return null;
        }

        // #401: Always capture or supply a UI SynchronizationContext before LanguageClient.StartAsync
        // so server notifications (publishDiagnostics, workspace/applyEdit, Disconnected) marshal onto the UI thread.
        var syncContext = ResolveUiSynchronizationContext();
        var client = new LanguageClient(new LanguageClientOptions
        {
            Name = spec.Id,
            ClientName = "Octopus.AwAUI",
            ClientVersion = "1.0.0",
            RootUri = rootUri,
            SynchronizationContext = syncContext,
            ShutdownTimeout = TimeSpan.FromSeconds(2),
        });

        try
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(_startTimeout);

            await StartClientWithSyncContextAsync(client, transport.Input, transport.Output, syncContext, timeoutCts.Token)
                .ConfigureAwait(false);
        }
        catch (Exception)
        {
            await DisposeClientAndTransportAsync(client, transport).ConfigureAwait(false);
            return null;
        }

        if (Volatile.Read(ref _disposed) != 0)
        {
            await DisposeClientAndTransportAsync(client, transport).ConfigureAwait(false);
            return null;
        }

        var managed = new ManagedServer(key, client, transport, _idleShutdownDelay, OnServerIdle);
        client.DiagnosticsPublished += managed.OnDiagnosticsPublished;
        client.Disconnected += managed.OnDisconnected;
        managed.DiagnosticsReceived += HandleDiagnosticsPublished;
        managed.DisconnectedReceived += HandleServerDisconnected;
        return managed;
    }

    private Task StartClientWithSyncContextAsync(
        LanguageClient client,
        Stream input,
        Stream output,
        SynchronizationContext? uiContext,
        CancellationToken cancellationToken)
    {
        // #401: When called from a ThreadPool thread where SynchronizationContext.Current is null, marshal
        // LanguageClient.StartAsync onto the UI dispatcher/sync context so internal JsonRpcConnection captures it.
        if (SynchronizationContext.Current is null && _dispatcher is not null)
        {
            return _dispatcher.InvokeAsync(async () =>
            {
                var previous = SynchronizationContext.Current;
                if (previous is null && uiContext is not null)
                {
                    SynchronizationContext.SetSynchronizationContext(uiContext);
                }

                try
                {
                    await client.StartAsync(input, output, cancellationToken).ConfigureAwait(false);
                }
                finally
                {
                    if (previous is null && uiContext is not null)
                    {
                        SynchronizationContext.SetSynchronizationContext(null);
                    }
                }

                return true;
            }, cancellationToken);
        }

        if (SynchronizationContext.Current is null && uiContext is not null)
        {
            var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            uiContext.Post(_ => _ = RunStartAsync(client, input, output, uiContext, cancellationToken, tcs), null);
            return tcs.Task;
        }

        return client.StartAsync(input, output, cancellationToken);
    }

    private static async Task RunStartAsync(
        LanguageClient client,
        Stream input,
        Stream output,
        SynchronizationContext uiContext,
        CancellationToken cancellationToken,
        TaskCompletionSource tcs)
    {
        var previous = SynchronizationContext.Current;
        if (previous is null)
        {
            SynchronizationContext.SetSynchronizationContext(uiContext);
        }

        try
        {
            await client.StartAsync(input, output, cancellationToken).ConfigureAwait(false);
            tcs.TrySetResult();
        }
        catch (OperationCanceledException ex)
        {
            tcs.TrySetCanceled(ex.CancellationToken);
        }
        catch (Exception ex)
        {
            tcs.TrySetException(ex);
        }
        finally
        {
            if (previous is null)
            {
                SynchronizationContext.SetSynchronizationContext(null);
            }
        }
    }

    private SynchronizationContext? ResolveUiSynchronizationContext()
    {
        if (_explicitSyncContext is not null)
        {
            return _explicitSyncContext;
        }

        if (_dispatcher is not null)
        {
            return new AwDispatcherSynchronizationContext(_dispatcher);
        }

        return SynchronizationContext.Current;
    }

    private Task<T> InvokeOnUiAsync<T>(Func<T> work, CancellationToken cancellationToken)
    {
        if (_dispatcher is null || _dispatcher.CheckAccess())
        {
            return Task.FromResult(work());
        }

        return _dispatcher.InvokeAsync(() => Task.FromResult(work()), cancellationToken);
    }

    private static AwLspTransportSession? LaunchStdioProcess(AwLspServerLaunchRequest request)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = request.ExecutablePath,
            WorkingDirectory = Directory.Exists(request.Key.WorkspaceRoot) ? request.Key.WorkspaceRoot : Environment.CurrentDirectory,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };

        foreach (var arg in request.Spec.Arguments)
        {
            startInfo.ArgumentList.Add(arg);
        }

        var process = new Process { StartInfo = startInfo };
        try
        {
            if (!process.Start())
            {
                process.Dispose();
                return null;
            }
        }
        catch (Exception e) when (e is IOException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            process.Dispose();
            return null;
        }

        return new AwLspTransportSession(
            process.StandardOutput.BaseStream,
            process.StandardInput.BaseStream,
            () =>
            {
                try
                {
                    if (!process.HasExited)
                    {
                        process.Kill(entireProcessTree: true);
                    }
                }
                catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception)
                {
                }
                finally
                {
                    process.Dispose();
                }

                return ValueTask.CompletedTask;
            });
    }

    private void HandleDiagnosticsPublished(ManagedServer server, LanguageClientDiagnosticsEventArgs args)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        var errors = 0;
        var warnings = 0;
        foreach (var diag in args.Diagnostics)
        {
            if (diag.Severity == LanguageClientDiagnosticSeverity.Error)
            {
                errors++;
            }
            else if (diag.Severity == LanguageClientDiagnosticSeverity.Warning)
            {
                warnings++;
            }
        }

        var snapshot = new AwLspDiagnosticsSnapshot(args.DocumentUri, args.Diagnostics, errors, warnings);
        _diagnosticsByUri[args.DocumentUri.AbsoluteUri] = snapshot;

        if (_dispatcher is not null && !_dispatcher.CheckAccess())
        {
            _dispatcher.Post(() => DiagnosticsChanged?.Invoke(this, snapshot));
        }
        else
        {
            DiagnosticsChanged?.Invoke(this, snapshot);
        }
    }

    private void HandleServerDisconnected(ManagedServer server)
    {
        EvictServer(server);
        _ = DisposeServerAsync(server);
    }

    private void OnServerIdle(ManagedServer server)
    {
        EvictServer(server);
        _ = DisposeServerAsync(server);
    }

    private void EvictServer(ManagedServer server)
    {
        if (_servers.TryGetValue(server.Key, out var entry)
            && entry.IsValueCreated
            && entry.Value.IsCompletedSuccessfully
            && ReferenceEquals(entry.Value.Result, server))
        {
            _servers.TryRemove(new KeyValuePair<AwLspServerKey, Lazy<Task<ManagedServer?>>>(server.Key, entry));
        }
    }

    private async Task DisposeServerAsync(ManagedServer server)
    {
        server.DiagnosticsReceived -= HandleDiagnosticsPublished;
        server.DisconnectedReceived -= HandleServerDisconnected;
        server.Client.DiagnosticsPublished -= server.OnDiagnosticsPublished;
        server.Client.Disconnected -= server.OnDisconnected;
        server.DisposeTimer();
        await DisposeClientAndTransportAsync(server.Client, server.Transport).ConfigureAwait(false);
    }

    private static async Task DisposeClientAndTransportAsync(LanguageClient client, AwLspTransportSession transport)
    {
        try
        {
            using var stopCts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            await client.StopAsync(stopCts.Token).ConfigureAwait(false);
        }
        catch (Exception e) when (e is OperationCanceledException or IOException or InvalidOperationException or ObjectDisposedException)
        {
        }

        try
        {
            await client.DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception e) when (e is IOException or InvalidOperationException or ObjectDisposedException)
        {
        }

        await transport.DisposeAsync().ConfigureAwait(false);
    }

    private void OnSettingsChanged(object? sender, EventArgs e)
    {
        if (_settings is null)
        {
            return;
        }

        var exp = _settings.Current.Experiments;
        if (!exp.CodeEditor || !exp.LanguageServer)
        {
            _ = StopAllAsync();
        }
    }

    private static string NormalizeWorkspaceRoot(string workspaceRoot, bool isRemote) =>
        isRemote ? workspaceRoot.Replace('\\', '/').TrimEnd('/') : Path.GetFullPath(workspaceRoot);

    private static string GetParentDirectory(string filePath, bool isRemote)
    {
        if (!isRemote)
        {
            var full = Path.GetFullPath(filePath);
            return Path.GetDirectoryName(full) ?? full;
        }

        var normalized = filePath.Replace('\\', '/').TrimEnd('/');
        var cut = normalized.LastIndexOf('/');
        return cut > 0 ? normalized[..cut] : "/";
    }

    private sealed class ManagedServer
    {
        private readonly TimeSpan _idleDelay;
        private readonly Action<ManagedServer> _onIdle;
        private readonly Lock _gate = new();
        private Timer? _idleTimer;
        private int _refCount;
        private bool _retiring;

        public ManagedServer(
            AwLspServerKey key,
            LanguageClient client,
            AwLspTransportSession transport,
            TimeSpan idleDelay,
            Action<ManagedServer> onIdle)
        {
            Key = key;
            Client = client;
            Transport = transport;
            _idleDelay = idleDelay;
            _onIdle = onIdle;
        }

        public AwLspServerKey Key { get; }

        public LanguageClient Client { get; }

        public AwLspTransportSession Transport { get; }

        public event Action<ManagedServer, LanguageClientDiagnosticsEventArgs>? DiagnosticsReceived;

        public event Action<ManagedServer>? DisconnectedReceived;

        public void OnDiagnosticsPublished(object? sender, LanguageClientDiagnosticsEventArgs args) =>
            DiagnosticsReceived?.Invoke(this, args);

        public void OnDisconnected(object? sender, EventArgs args) =>
            DisconnectedReceived?.Invoke(this);

        public bool TryAcquire()
        {
            lock (_gate)
            {
                if (_retiring || !Client.IsRunning)
                {
                    return false;
                }

                _refCount++;
                _idleTimer?.Change(Timeout.Infinite, Timeout.Infinite);
                return true;
            }
        }

        public void Release()
        {
            lock (_gate)
            {
                if (_refCount > 0)
                {
                    _refCount--;
                }

                if (_refCount == 0 && !_retiring)
                {
                    if (_idleDelay <= TimeSpan.Zero)
                    {
                        _retiring = true;
                        _ = Task.Run(() => _onIdle(this));
                    }
                    else
                    {
                        _idleTimer ??= new Timer(static state => ((ManagedServer)state!).OnIdleTimer(), this, Timeout.Infinite, Timeout.Infinite);
                        _idleTimer.Change(_idleDelay, Timeout.InfiniteTimeSpan);
                    }
                }
            }
        }

        public void DisposeTimer()
        {
            lock (_gate)
            {
                _retiring = true;
                _idleTimer?.Dispose();
                _idleTimer = null;
            }
        }

        private void OnIdleTimer()
        {
            lock (_gate)
            {
                if (_refCount > 0 || _retiring)
                {
                    return;
                }

                _retiring = true;
            }

            _onIdle(this);
        }
    }

    private sealed class CallbackDisposable(Action onDispose) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                onDispose();
            }
        }
    }
}
