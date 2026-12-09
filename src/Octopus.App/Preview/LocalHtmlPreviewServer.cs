using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;

namespace Octopus.App.Preview;

/// <summary>
/// Loopback-only HTTP/1.1 static file server for previewing generated local <c>.html</c>/<c>.htm</c> files and
/// their assets safely without exposing <c>file://</c> URLs or any JS-to-C# native bridge.
/// <list type="bullet">
/// <item>Binds strictly to <c>127.0.0.1:0</c> (OS-assigned ephemeral port).</item>
/// <item>Requires a per-session cryptographically random URL path token (<c>http://127.0.0.1:{port}/{token}/...</c>).</item>
/// <item>Enforces canonical path + symlink containment strictly inside <see cref="RootDirectory"/>.</item>
/// <item>Optionally watches <see cref="RootDirectory"/> with debounce and raises <see cref="FilesChanged"/> for auto-reload.</item>
/// </list>
/// </summary>
public sealed class LocalHtmlPreviewServer : IDisposable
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
        [".map"] = "application/json; charset=utf-8",
        [".svg"] = "image/svg+xml",
        [".png"] = "image/png",
        [".jpg"] = "image/jpeg",
        [".jpeg"] = "image/jpeg",
        [".gif"] = "image/gif",
        [".webp"] = "image/webp",
        [".ico"] = "image/x-icon",
        [".avif"] = "image/avif",
        [".woff"] = "font/woff",
        [".woff2"] = "font/woff2",
        [".ttf"] = "font/ttf",
        [".otf"] = "font/otf",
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

    public LocalHtmlPreviewServer(
        string rootDirectory,
        string? entryFilePath = null,
        bool enableAutoReload = true)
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

        // Resolve any symlink on the root itself so descendant symlink comparisons use the same canonical prefix.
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
            var fullEntry = Path.GetFullPath(entryFilePath);
            var resolvedEntry = ResolveContainedFile(fullEntry)
                ?? throw new UnauthorizedAccessException($"Entry HTML file escapes preview root: {entryFilePath}");
            var relative = Path.GetRelativePath(_canonicalRoot, resolvedEntry)
                .Replace(Path.DirectorySeparatorChar, '/');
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
            catch (Exception)
            {
                // Platforms with tight inotify limits should still serve files without crashing.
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

    /// <summary>Raised (debounced) when files under <see cref="RootDirectory"/> change on disk.</summary>
    public event EventHandler? FilesChanged;

    /// <summary>Builds the tokenized loopback URL for a relative path under <see cref="RootDirectory"/>.</summary>
    public Uri BuildUri(string relativePath)
    {
        var normalized = (relativePath ?? string.Empty).Replace('\\', '/').TrimStart('/');
        var escaped = string.Join('/', normalized.Split('/', StringSplitOptions.RemoveEmptyEntries).Select(Uri.EscapeDataString));
        return new Uri(BaseUri, escaped);
    }

    /// <summary>Maps a file extension to its safe HTTP Content-Type header value.</summary>
    public static string GetMimeType(string filePath)
    {
        var ext = Path.GetExtension(filePath);
        return !string.IsNullOrEmpty(ext) && MimeTypes.TryGetValue(ext, out var mime)
            ? mime
            : "application/octet-stream";
    }

    private void OnWatcherEvent(object sender, FileSystemEventArgs e)
    {
        if (Volatile.Read(ref _disposed) != 0) return;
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
        if (Volatile.Read(ref _disposed) != 0) return;
        FilesChanged?.Invoke(this, EventArgs.Empty);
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
            catch (OperationCanceledException)
            {
                break;
            }
            catch (ObjectDisposedException)
            {
                break;
            }
            catch (SocketException)
            {
                if (ct.IsCancellationRequested) break;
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

                // Strip query string and fragment before routing.
                var queryIdx = rawTarget.IndexOfAny(['?', '#']);
                var rawPath = queryIdx >= 0 ? rawTarget[..queryIdx] : rawTarget;

                // Reject raw traversal markers before decoding as well as after decoding.
                if (rawPath.Contains('\0') || rawPath.Contains('\\'))
                {
                    await WriteStatusAsync(stream, 403, "Forbidden", ct).ConfigureAwait(false);
                    return;
                }

                var expectedPrefix = "/" + Token + "/";
                if (!rawPath.StartsWith(expectedPrefix, StringComparison.Ordinal))
                {
                    await WriteStatusAsync(stream, 403, "Forbidden", ct).ConfigureAwait(false);
                    return;
                }

                var relativeEncoded = rawPath[expectedPrefix.Length..];
                if (ContainsTraversalSegment(relativeEncoded))
                {
                    await WriteStatusAsync(stream, 403, "Forbidden", ct).ConfigureAwait(false);
                    return;
                }

                string relativeDecoded;
                try
                {
                    relativeDecoded = Uri.UnescapeDataString(relativeEncoded);
                }
                catch (UriFormatException)
                {
                    await WriteStatusAsync(stream, 400, "Bad Request", ct).ConfigureAwait(false);
                    return;
                }

                if (relativeDecoded.Contains('\0')
                    || relativeDecoded.Contains('\\')
                    || ContainsTraversalSegment(relativeDecoded))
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
                    // Distinguish missing file within root from escape attempt.
                    var fullCandidate = Path.GetFullPath(candidate);
                    if (IsInsideCanonicalRoot(fullCandidate) && !File.Exists(fullCandidate) && !HasEscapingSymlinkAncestor(fullCandidate))
                    {
                        await WriteStatusAsync(stream, 404, "Not Found", ct).ConfigureAwait(false);
                    }
                    else
                    {
                        await WriteStatusAsync(stream, 403, "Forbidden", ct).ConfigureAwait(false);
                    }
                    return;
                }

                var payload = await File.ReadAllBytesAsync(safeFile, ct).ConfigureAwait(false);
                var contentType = GetMimeType(safeFile);
                var header = string.Create(
                    CultureInfo.InvariantCulture,
                    $"HTTP/1.1 200 OK\r\nContent-Type: {contentType}\r\nContent-Length: {payload.Length}\r\nX-Content-Type-Options: nosniff\r\nCache-Control: no-store\r\nConnection: close\r\n\r\n");
                var headerBytes = Encoding.ASCII.GetBytes(header);
                await stream.WriteAsync(headerBytes, ct).ConfigureAwait(false);
                if (!isHead && payload.Length > 0)
                {
                    await stream.WriteAsync(payload, ct).ConfigureAwait(false);
                }
                await stream.FlushAsync(ct).ConfigureAwait(false);
            }
            catch (Exception)
            {
                // Ignore client disconnect or cancellation noise on loopback sockets.
            }
        }
    }

    private string? ResolveContainedFile(string candidatePath)
    {
        string fullCandidate;
        try
        {
            fullCandidate = Path.GetFullPath(candidatePath);
        }
        catch (Exception)
        {
            return null;
        }

        if (!IsInsideCanonicalRoot(fullCandidate))
        {
            return null;
        }

        if (HasEscapingSymlinkAncestor(fullCandidate))
        {
            return null;
        }

        if (!File.Exists(fullCandidate))
        {
            return null;
        }

        try
        {
            var info = new FileInfo(fullCandidate);
            var resolved = info.ResolveLinkTarget(returnFinalTarget: true)?.FullName ?? info.FullName;
            var canonicalResolved = Path.GetFullPath(resolved);
            return IsInsideCanonicalRoot(canonicalResolved) && File.Exists(canonicalResolved)
                ? canonicalResolved
                : null;
        }
        catch (Exception)
        {
            return null;
        }
    }

    private bool HasEscapingSymlinkAncestor(string fullPath)
    {
        try
        {
            var relative = Path.GetRelativePath(_canonicalRoot, fullPath);
            if (relative == "." || relative.StartsWith("..", StringComparison.Ordinal))
            {
                return true;
            }

            var current = _canonicalRoot;
            var parts = relative.Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries);
            for (var i = 0; i < parts.Length; i++)
            {
                current = Path.Combine(current, parts[i]);
                if (Directory.Exists(current))
                {
                    var dirInfo = new DirectoryInfo(current);
                    if (dirInfo.LinkTarget is not null)
                    {
                        var resolved = dirInfo.ResolveLinkTarget(returnFinalTarget: true)?.FullName;
                        if (resolved is null || !IsInsideCanonicalRoot(Path.GetFullPath(resolved)))
                        {
                            return true;
                        }
                    }
                }
                else if (File.Exists(current))
                {
                    var fileInfo = new FileInfo(current);
                    if (fileInfo.LinkTarget is not null)
                    {
                        var resolved = fileInfo.ResolveLinkTarget(returnFinalTarget: true)?.FullName;
                        if (resolved is null || !IsInsideCanonicalRoot(Path.GetFullPath(resolved)))
                        {
                            return true;
                        }
                    }
                }
            }
            return false;
        }
        catch (Exception)
        {
            return true;
        }
    }

    private bool IsInsideCanonicalRoot(string fullPath) =>
        fullPath.Equals(_canonicalRoot, _pathComparison)
        || fullPath.StartsWith(_canonicalRootPrefix, _pathComparison);

    private static bool ContainsTraversalSegment(string path)
    {
        foreach (var segment in path.Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            if (segment is "." or ".."
                || segment.Equals("%2e", StringComparison.OrdinalIgnoreCase)
                || segment.Equals("%2e%2e", StringComparison.OrdinalIgnoreCase)
                || segment.Contains("%2f", StringComparison.OrdinalIgnoreCase)
                || segment.Contains("%5c", StringComparison.OrdinalIgnoreCase))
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
            if (read <= 0) break;
            ms.Write(buffer, 0, read);
            var span = ms.GetBuffer().AsSpan(0, (int)ms.Length);
            var lineEnd = span.IndexOf("\r\n"u8);
            if (lineEnd >= 0)
            {
                return Encoding.ASCII.GetString(span[..lineEnd]);
            }
            var lfEnd = span.IndexOf((byte)'\n');
            if (lfEnd >= 0)
            {
                return Encoding.ASCII.GetString(span[..lfEnd]).TrimEnd('\r');
            }
        }
        return null;
    }

    private static async Task WriteStatusAsync(NetworkStream stream, int statusCode, string reason, CancellationToken ct)
    {
        var body = Encoding.UTF8.GetBytes(string.Create(CultureInfo.InvariantCulture, $"{statusCode} {reason}\n"));
        var header = string.Create(
            CultureInfo.InvariantCulture,
            $"HTTP/1.1 {statusCode} {reason}\r\nContent-Type: text/plain; charset=utf-8\r\nContent-Length: {body.Length}\r\nX-Content-Type-Options: nosniff\r\nCache-Control: no-store\r\nConnection: close\r\n\r\n");
        var headerBytes = Encoding.ASCII.GetBytes(header);
        await stream.WriteAsync(headerBytes, ct).ConfigureAwait(false);
        await stream.WriteAsync(body, ct).ConfigureAwait(false);
        await stream.FlushAsync(ct).ConfigureAwait(false);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        try { _watcher?.Dispose(); } catch (Exception) { }
        try { _debounceTimer?.Dispose(); } catch (Exception) { }
        try { _cts.Cancel(); } catch (Exception) { }
        try { _listener.Stop(); } catch (Exception) { }
        try { _acceptLoop.Wait(TimeSpan.FromMilliseconds(250)); } catch (Exception) { }
        try { _cts.Dispose(); } catch (Exception) { }
    }
}
