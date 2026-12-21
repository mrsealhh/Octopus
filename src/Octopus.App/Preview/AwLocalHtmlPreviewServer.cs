using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;

namespace Octopus.App.Preview;

/// <summary>
/// Loopback-only HTTP/1.1 static file server for previewing local HTML files safely with per-session random
/// path token and canonical root containment.
/// </summary>
public sealed class AwLocalHtmlPreviewServer : IDisposable
{
    private const int MaxRequestHeaderBytes = 16 * 1024;
    private static readonly TimeSpan ReloadDebounce = TimeSpan.FromMilliseconds(200);

    private static readonly Dictionary<string, string> MimeTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        [".html"] = "text/html; charset=utf-8",
        [".htm"] = "text/html; charset=utf-8",
        [".js"] = "text/javascript; charset=utf-8",
        [".mjs"] = "text/javascript; charset=utf-8",
        [".css"] = "text/css; charset=utf-8",
        [".json"] = "application/json; charset=utf-8",
        [".svg"] = "image/svg+xml",
        [".png"] = "image/png",
        [".jpg"] = "image/jpeg",
        [".jpeg"] = "image/jpeg",
        [".gif"] = "image/gif",
        [".webp"] = "image/webp",
        [".ico"] = "image/x-icon",
        [".woff2"] = "font/woff2",
        [".txt"] = "text/plain; charset=utf-8",
        [".xml"] = "application/xml; charset=utf-8",
        [".wasm"] = "application/wasm",
    };

    private readonly TcpListener _listener;
    private readonly CancellationTokenSource _cts = new();
    private readonly Task _acceptLoop;
    private readonly FileSystemWatcher? _watcher;
    private readonly Timer? _debounceTimer;
    private readonly string _canonicalRoot;
    private readonly string _canonicalRootPrefix;
    private readonly StringComparison _pathComparison;
    private int _disposed;

    public AwLocalHtmlPreviewServer(string rootDirectory, string? entryFilePath = null, bool enableAutoReload = true)
    {
        if (string.IsNullOrWhiteSpace(rootDirectory))
        {
            throw new ArgumentException("Root directory must be provided.", nameof(rootDirectory));
        }

        var fullRoot = Path.GetFullPath(rootDirectory);
        if (!Directory.Exists(fullRoot))
        {
            throw new DirectoryNotFoundException($"Preview root directory does not exist: {fullRoot}");
        }

        var rootInfo = new DirectoryInfo(fullRoot);
        var resolvedRoot = rootInfo.ResolveLinkTarget(returnFinalTarget: true)?.FullName ?? rootInfo.FullName;
        _canonicalRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(resolvedRoot));
        _canonicalRootPrefix = _canonicalRoot + Path.DirectorySeparatorChar;
        _pathComparison = OperatingSystem.IsLinux() ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;

        RootDirectory = _canonicalRoot;
        Token = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));

        _listener = new TcpListener(IPAddress.Loopback, 0);
        _listener.Start();
        Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        BaseUri = new Uri(string.Create(CultureInfo.InvariantCulture, $"http://127.0.0.1:{Port}/{Token}/"));

        if (!string.IsNullOrWhiteSpace(entryFilePath))
        {
            var resolvedEntry = ResolveContainedFile(Path.GetFullPath(entryFilePath))
                ?? throw new UnauthorizedAccessException($"Entry HTML file escapes preview root: {entryFilePath}");
            var relative = Path.GetRelativePath(_canonicalRoot, resolvedEntry).Replace(Path.DirectorySeparatorChar, '/');
            var escapedPath = string.Join('/', relative.Split('/').Select(Uri.EscapeDataString));
            EntryUri = new Uri(BaseUri, escapedPath);
        }
        else
        {
            EntryUri = BaseUri;
        }

        if (enableAutoReload)
        {
            _debounceTimer = new Timer(OnDebounceElapsed, null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
            try
            {
                _watcher = new FileSystemWatcher(_canonicalRoot)
                {
                    IncludeSubdirectories = true,
                    NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite | NotifyFilters.Size,
                    EnableRaisingEvents = true,
                };
                _watcher.Changed += OnWatcherEvent;
                _watcher.Created += OnWatcherEvent;
                _watcher.Renamed += OnWatcherEvent;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
            {
                _watcher?.Dispose();
                _watcher = null;
            }
        }

        _acceptLoop = Task.Run(() => AcceptLoopAsync(_cts.Token));
    }

    public int Port { get; }

    public string Token { get; }

    public string RootDirectory { get; }

    public Uri BaseUri { get; }

    public Uri EntryUri { get; }

    public event EventHandler? FilesChanged;

    public event EventHandler? ReloadRequested;

    public static string GetMimeType(string filePath)
    {
        var ext = Path.GetExtension(filePath);
        return !string.IsNullOrEmpty(ext) && MimeTypes.TryGetValue(ext, out var mime)
            ? mime
            : "application/octet-stream";
    }

    private void OnWatcherEvent(object sender, FileSystemEventArgs e)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        try
        {
            _debounceTimer?.Change(ReloadDebounce, Timeout.InfiniteTimeSpan);
        }
        catch (ObjectDisposedException)
        {
        }
    }

    private void OnDebounceElapsed(object? state)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        FilesChanged?.Invoke(this, EventArgs.Empty);
        ReloadRequested?.Invoke(this, EventArgs.Empty);
    }

    private async Task AcceptLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await _listener.AcceptTcpClientAsync(ct).ConfigureAwait(false);
            }
            catch (Exception e) when (e is OperationCanceledException or ObjectDisposedException or SocketException)
            {
                if (ct.IsCancellationRequested || e is OperationCanceledException or ObjectDisposedException)
                {
                    break;
                }

                continue;
            }

            _ = Task.Run(() => HandleClientAsync(client, ct), CancellationToken.None);
        }
    }

    private async Task HandleClientAsync(TcpClient client, CancellationToken ct)
    {
        using (client)
        {
            try
            {
                client.ReceiveTimeout = 5000;
                client.SendTimeout = 5000;
                using var stream = client.GetStream();

                var requestLine = await ReadRequestLineAsync(stream, ct).ConfigureAwait(false);
                if (string.IsNullOrWhiteSpace(requestLine))
                {
                    await WriteStatusAsync(stream, 400, "Bad Request", ct).ConfigureAwait(false);
                    return;
                }

                var parts = requestLine.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length < 2)
                {
                    await WriteStatusAsync(stream, 400, "Bad Request", ct).ConfigureAwait(false);
                    return;
                }

                var method = parts[0];
                var rawTarget = parts[1];
                var isHead = method.Equals("HEAD", StringComparison.OrdinalIgnoreCase);
                if (!isHead && !method.Equals("GET", StringComparison.OrdinalIgnoreCase))
                {
                    await WriteStatusAsync(stream, 405, "Method Not Allowed", ct).ConfigureAwait(false);
                    return;
                }

                var queryIdx = rawTarget.IndexOfAny(['?', '#']);
                var rawPath = queryIdx >= 0 ? rawTarget[..queryIdx] : rawTarget;
                var expectedPrefix = "/" + Token + "/";
                if (rawPath.Contains('\0') || rawPath.Contains('\\') || !rawPath.StartsWith(expectedPrefix, StringComparison.Ordinal))
                {
                    await WriteStatusAsync(stream, 403, "Forbidden", ct).ConfigureAwait(false);
                    return;
                }

                var relativeEncoded = rawPath[expectedPrefix.Length..];
                var relativeDecoded = Uri.UnescapeDataString(relativeEncoded);
                if (relativeDecoded.Contains('\0') || relativeDecoded.Contains('\\') || ContainsTraversal(relativeDecoded))
                {
                    await WriteStatusAsync(stream, 403, "Forbidden", ct).ConfigureAwait(false);
                    return;
                }

                var segments = relativeDecoded.Split('/', StringSplitOptions.RemoveEmptyEntries);
                var candidate = segments.Length == 0
                    ? Path.Combine(_canonicalRoot, "index.html")
                    : Path.Combine([_canonicalRoot, .. segments]);
                if (Directory.Exists(candidate))
                {
                    candidate = Path.Combine(candidate, "index.html");
                }

                var safeFile = ResolveContainedFile(candidate);
                if (safeFile is null)
                {
                    await WriteStatusAsync(stream, 404, "Not Found", ct).ConfigureAwait(false);
                    return;
                }

                var payload = await File.ReadAllBytesAsync(safeFile, ct).ConfigureAwait(false);
                var header = string.Create(
                    CultureInfo.InvariantCulture,
                    $"HTTP/1.1 200 OK\r\nContent-Type: {GetMimeType(safeFile)}\r\nContent-Length: {payload.Length}\r\nX-Content-Type-Options: nosniff\r\nCache-Control: no-store\r\nConnection: close\r\n\r\n");
                await stream.WriteAsync(Encoding.ASCII.GetBytes(header), ct).ConfigureAwait(false);
                if (!isHead && payload.Length > 0)
                {
                    await stream.WriteAsync(payload, ct).ConfigureAwait(false);
                }

                await stream.FlushAsync(ct).ConfigureAwait(false);
            }
            catch (Exception e) when (e is IOException or SocketException or UriFormatException or OperationCanceledException)
            {
            }
        }
    }

    private string? ResolveContainedFile(string candidatePath)
    {
        var fullCandidate = Path.GetFullPath(candidatePath);
        if (!IsInsideCanonicalRoot(fullCandidate) || !File.Exists(fullCandidate))
        {
            return null;
        }

        var info = new FileInfo(fullCandidate);
        var resolved = info.ResolveLinkTarget(returnFinalTarget: true)?.FullName ?? info.FullName;
        var canonical = Path.GetFullPath(resolved);
        return IsInsideCanonicalRoot(canonical) && File.Exists(canonical) ? canonical : null;
    }

    private bool IsInsideCanonicalRoot(string fullPath) =>
        fullPath.Equals(_canonicalRoot, _pathComparison)
        || fullPath.StartsWith(_canonicalRootPrefix, _pathComparison);

    private static bool ContainsTraversal(string path)
    {
        foreach (var segment in path.Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            if (segment is "." or "..")
            {
                return true;
            }
        }

        return false;
    }

    private static async Task<string?> ReadRequestLineAsync(NetworkStream stream, CancellationToken ct)
    {
        var buffer = new byte[1024];
        using var ms = new MemoryStream();
        while (ms.Length < MaxRequestHeaderBytes)
        {
            var read = await stream.ReadAsync(buffer, ct).ConfigureAwait(false);
            if (read <= 0)
            {
                break;
            }

            ms.Write(buffer, 0, read);
            var span = ms.GetBuffer().AsSpan(0, (int)ms.Length);
            var crlf = span.IndexOf("\r\n"u8);
            if (crlf >= 0)
            {
                return Encoding.ASCII.GetString(span[..crlf]);
            }

            var lf = span.IndexOf((byte)'\n');
            if (lf >= 0)
            {
                return Encoding.ASCII.GetString(span[..lf]).TrimEnd('\r');
            }
        }

        return null;
    }

    private static async Task WriteStatusAsync(NetworkStream stream, int code, string reason, CancellationToken ct)
    {
        var body = Encoding.UTF8.GetBytes(string.Create(CultureInfo.InvariantCulture, $"{code} {reason}\n"));
        var header = string.Create(
            CultureInfo.InvariantCulture,
            $"HTTP/1.1 {code} {reason}\r\nContent-Type: text/plain; charset=utf-8\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n");
        await stream.WriteAsync(Encoding.ASCII.GetBytes(header), ct).ConfigureAwait(false);
        await stream.WriteAsync(body, ct).ConfigureAwait(false);
        await stream.FlushAsync(ct).ConfigureAwait(false);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _watcher?.Dispose();
        _debounceTimer?.Dispose();
        _cts.Cancel();
        _listener.Stop();
        try
        {
            _acceptLoop.Wait(TimeSpan.FromMilliseconds(250));
        }
        catch (AggregateException)
        {
        }

        _cts.Dispose();
    }
}
