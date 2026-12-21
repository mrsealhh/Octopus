using System.Formats.Tar;
using System.IO.Compression;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using Octopus.App.Remote;
using Octopus.Remote.Relay;

namespace Octopus.Host;

/// <summary>
/// Isolated in-place hot-updater for <c>octopus-host</c> inside cloud containers managed by
/// <c>octopus-supervisor</c> (PID 1). Stages and verifies new host runtime archives under
/// <c>OCTOPUS_RUNTIME_DIR</c>, atomically swaps the <c>current</c> symlink, and exits with code 75
/// so only the <c>octopus-host</c> process restarts while the container and all user services stay up.
/// </summary>
internal sealed partial class CloudHostUpdater : IDisposable
{
    public const int HotReloadExitCode = 75;
    private const long MaxArchiveBytes = 256L * 1024 * 1024;

    private readonly string _runtimeDir;
    private readonly Uri? _relayOrigin;
    private readonly Func<string, string?, string?, CancellationToken, Task> _reportStatus;
    private readonly Action _requestHotReload;
    private readonly Func<string?>? _getOnlineDeviceId;
    private readonly HttpClient _http;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private volatile bool _bootHealthyMarked;
    private volatile bool _hotReloadRequested;

    public CloudHostUpdater(
        CloudHostOptions options,
        RemoteHostRuntime hostRuntime,
        Action requestHotReload,
        HttpClient? httpClient = null)
        : this(
            runtimeDir: Environment.GetEnvironmentVariable("OCTOPUS_RUNTIME_DIR") ?? "/var/lib/octopus/runtime",
            relayUrl: options.RelayUrl,
            reportStatus: hostRuntime.ReportRelayHostUpdateStatusAsync,
            requestHotReload: requestHotReload,
            httpClient: httpClient,
            getOnlineDeviceId: () => hostRuntime.RelayState == RelayLinkState.Online ? hostRuntime.Service?.Identity.Id : null)
    {
    }

    internal CloudHostUpdater(
        string runtimeDir,
        string? relayUrl,
        Func<string, string?, string?, CancellationToken, Task> reportStatus,
        Action requestHotReload,
        HttpClient? httpClient = null,
        string? currentVersionOverride = null,
        bool? hotUpdateSupportedOverride = null,
        string? baseImageVersionOverride = null,
        string? hostArchOverride = null,
        Func<string?>? getOnlineDeviceId = null)
    {
        _runtimeDir = Path.GetFullPath(runtimeDir);
        _relayOrigin = Uri.TryCreate(relayUrl, UriKind.Absolute, out var parsed) ? parsed : null;
        _reportStatus = reportStatus;
        _requestHotReload = requestHotReload;
        _getOnlineDeviceId = getOnlineDeviceId;
        _http = httpClient ?? new HttpClient(RelayHttp.CreateHandler())
        {
            Timeout = TimeSpan.FromMinutes(3),
        };
        _ownsHttp = httpClient is null;

        CurrentVersion = currentVersionOverride ?? ResolveCurrentVersion();
        HotUpdateSupported = hotUpdateSupportedOverride ?? !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("OCTOPUS_SUPERVISOR_VERSION"));
        BaseImageVersion = baseImageVersionOverride ?? ResolveBaseImageVersion();
        HostArch = NormalizeHostArch(hostArchOverride) ?? ResolveCurrentHostArch();
    }

    private readonly bool _ownsHttp;

    public string CurrentVersion { get; }
    public bool HotUpdateSupported { get; }
    public string? BaseImageVersion { get; }
    public string HostArch { get; }
    public bool HotReloadRequested => _hotReloadRequested;

    [GeneratedRegex(@"^[A-Za-z0-9][A-Za-z0-9._-]{0,63}$", RegexOptions.CultureInvariant)]
    private static partial Regex SafeVersionPattern();

    [GeneratedRegex(@"^[0-9a-fA-F]{64}$", RegexOptions.CultureInvariant)]
    private static partial Regex Sha256Pattern();

    /// <summary>
    /// Prunes superseded release directories after the boot validator accepts the relay connection.
    /// </summary>
    public void MarkBootHealthy()
    {
        if (!HotUpdateSupported || _bootHealthyMarked) return;
        _bootHealthyMarked = true;
        try
        {
            PruneOldReleases();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Console.Error.WriteLine($"[octopus-host] failed to finalize boot health state: {ex.Message}");
        }
    }

    public async Task ApplyUpdateAsync(RelayHostUpdateRequest request, CancellationToken cancellationToken)
    {
        if (!await _gate.WaitAsync(0, cancellationToken).ConfigureAwait(false))
        {
            Console.WriteLine($"[octopus-host] ignoring duplicate host-update request for {request.Version} (update already in progress).");
            return;
        }

        string? stagingDir = null;
        string? archivePath = null;
        try
        {
            if (!HotUpdateSupported)
            {
                await ReportFailedAsync(request.Version, "hot_update_unsupported_container_requires_upgrade", cancellationToken).ConfigureAwait(false);
                return;
            }

            var version = request.Version.Trim();
            if (!SafeVersionPattern().IsMatch(version) || version.Contains("..", StringComparison.Ordinal))
            {
                await ReportFailedAsync(version, "invalid_target_version", cancellationToken).ConfigureAwait(false);
                return;
            }

            if (string.Equals(version, CurrentVersion, StringComparison.OrdinalIgnoreCase))
            {
                Console.WriteLine($"[octopus-host] already running target version {version}.");
                await _reportStatus("idle", version, null, cancellationToken).ConfigureAwait(false);
                return;
            }

            var expectedSha = request.Sha256.Trim().ToLowerInvariant();
            if (!Sha256Pattern().IsMatch(expectedSha))
            {
                await ReportFailedAsync(version, "invalid_sha256", cancellationToken).ConfigureAwait(false);
                return;
            }

            if (!Uri.TryCreate(request.DownloadUrl.Trim(), UriKind.Absolute, out var downloadUri)
                || !IsAllowedDownloadUri(downloadUri))
            {
                await ReportFailedAsync(version, "invalid_download_url", cancellationToken).ConfigureAwait(false);
                return;
            }

            if (request.Size is > MaxArchiveBytes)
            {
                await ReportFailedAsync(version, "archive_too_large", cancellationToken).ConfigureAwait(false);
                return;
            }

            if (File.Exists(Path.Combine(_runtimeDir, CloudHostBootValidation.PendingFile)))
            {
                await ReportFailedAsync(version, "previous_update_not_validated", cancellationToken).ConfigureAwait(false);
                return;
            }

            var releasesRoot = Path.Combine(_runtimeDir, "releases");
            var stagingRoot = Path.Combine(_runtimeDir, "staging");
            Directory.CreateDirectory(releasesRoot);
            Directory.CreateDirectory(stagingRoot);

            Console.WriteLine($"[octopus-host] starting isolated hot update {CurrentVersion} -> {version} from {downloadUri}");
            await _reportStatus("downloading", version, null, cancellationToken).ConfigureAwait(false);

            var nonce = Guid.NewGuid().ToString("N")[..8];
            archivePath = Path.Combine(stagingRoot, $"{version}-{nonce}.tar.gz");
            stagingDir = Path.Combine(stagingRoot, $"{version}-{nonce}");

            var actualSha = await DownloadAndHashAsync(downloadUri, archivePath, cancellationToken).ConfigureAwait(false);
            if (!string.Equals(actualSha, expectedSha, StringComparison.OrdinalIgnoreCase))
            {
                await ReportFailedAsync(version, "sha256_mismatch", cancellationToken).ConfigureAwait(false);
                return;
            }

            ExtractTarGzSafely(archivePath, stagingDir);

            var hostBinary = Path.Combine(stagingDir, "octopus-host");
            if (!File.Exists(hostBinary))
            {
                await ReportFailedAsync(version, "missing_host_binary", cancellationToken).ConfigureAwait(false);
                return;
            }

            if (!IsCompatibleElfArchitecture(hostBinary, HostArch, out var detectedArch))
            {
                await ReportFailedAsync(version, $"arch_mismatch:expected_{HostArch}_got_{detectedArch}", cancellationToken).ConfigureAwait(false);
                return;
            }

            EnsureExecutable(hostBinary);
            var signalBinary = Path.Combine(stagingDir, "octopus-signal");
            if (File.Exists(signalBinary))
            {
                EnsureExecutable(signalBinary);
            }

            // Persist the version marker alongside the extracted runtime so next startup reports it cleanly.
            var versionFile = Path.Combine(stagingDir, "version.txt");
            if (!File.Exists(versionFile))
            {
                await File.WriteAllTextAsync(versionFile, version + "\n", cancellationToken).ConfigureAwait(false);
            }

            var onlineDeviceId = _getOnlineDeviceId?.Invoke();
            if (_getOnlineDeviceId is not null && string.IsNullOrWhiteSpace(onlineDeviceId))
            {
                await ReportFailedAsync(version, "host_offline_before_activation", cancellationToken).ConfigureAwait(false);
                return;
            }

            var targetReleaseDir = Path.Combine(releasesRoot, version);
            if (Directory.Exists(targetReleaseDir))
            {
                var backupOld = Path.Combine(stagingRoot, $"{version}-old-{nonce}");
                Directory.Move(targetReleaseDir, backupOld);
                TryDeleteDirectory(backupOld);
            }

            Directory.Move(stagingDir, targetReleaseDir);
            stagingDir = null;

            ActivateReleaseSymlink(targetReleaseDir, version, onlineDeviceId);

            Console.WriteLine($"[octopus-host] staged runtime {version}; signaling supervisor for zero-container-restart reload...");
            await _reportStatus("restarting", version, null, cancellationToken).ConfigureAwait(false);
            try { await Task.Delay(250, cancellationToken).ConfigureAwait(false); }
            catch (OperationCanceledException) { }

            _hotReloadRequested = true;
            _requestHotReload();
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[octopus-host] hot update failed: {ex.GetType().Name}: {ex.Message}");
            await ReportFailedAsync(request.Version, $"{ex.GetType().Name}: {ex.Message}", CancellationToken.None).ConfigureAwait(false);
        }
        finally
        {
            TryDeleteFile(archivePath);
            TryDeleteDirectory(stagingDir);
            _gate.Release();
        }
    }

    private async Task ReportFailedAsync(string version, string error, CancellationToken cancellationToken)
    {
        var trimmed = error.Length > 240 ? error[..240] : error;
        try
        {
            await _reportStatus("failed", version, trimmed, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception)
        {
        }
    }

    private bool IsAllowedDownloadUri(Uri uri)
    {
        if (string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        // Allow http:// only when matching the explicitly configured relay origin (local dev/tests).
        return _relayOrigin is not null
            && string.Equals(uri.Scheme, _relayOrigin.Scheme, StringComparison.OrdinalIgnoreCase)
            && string.Equals(uri.Host, _relayOrigin.Host, StringComparison.OrdinalIgnoreCase)
            && uri.Port == _relayOrigin.Port;
    }

    private async Task<string> DownloadAndHashAsync(Uri downloadUri, string archivePath, CancellationToken cancellationToken)
    {
        using var response = await _http.GetAsync(downloadUri, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();

        if (response.Content.Headers.ContentLength is > MaxArchiveBytes)
        {
            throw new InvalidOperationException("Archive exceeds maximum allowed size.");
        }

        await using var input = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        await using var output = new FileStream(archivePath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, useAsync: true);
        using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);

        var buffer = new byte[81920];
        long total = 0;
        while (true)
        {
            var read = await input.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
            if (read == 0) break;
            total += read;
            if (total > MaxArchiveBytes)
            {
                throw new InvalidOperationException("Archive exceeded maximum allowed size while downloading.");
            }

            hasher.AppendData(buffer, 0, read);
            await output.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
        }

        return Convert.ToHexStringLower(hasher.GetHashAndReset());
    }

    internal static void ExtractTarGzSafely(string archivePath, string destinationDir)
    {
        Directory.CreateDirectory(destinationDir);
        var fullDest = Path.GetFullPath(destinationDir);
        var prefix = fullDest.EndsWith(Path.DirectorySeparatorChar) ? fullDest : fullDest + Path.DirectorySeparatorChar;

        using var fileStream = File.OpenRead(archivePath);
        using var gzipStream = new GZipStream(fileStream, CompressionMode.Decompress);
        using var reader = new TarReader(gzipStream);

        while (reader.GetNextEntry() is { } entry)
        {
            var rawName = entry.Name.Replace('\\', '/').TrimStart('/');
            while (rawName.StartsWith("./", StringComparison.Ordinal))
            {
                rawName = rawName[2..];
            }

            if (string.IsNullOrEmpty(rawName) || rawName == ".")
            {
                continue;
            }

            var targetPath = Path.GetFullPath(Path.Combine(fullDest, rawName));
            if (!targetPath.StartsWith(prefix, StringComparison.Ordinal))
            {
                throw new InvalidOperationException($"Archive entry '{entry.Name}' escapes destination directory.");
            }

            switch (entry.EntryType)
            {
                case TarEntryType.Directory:
                    Directory.CreateDirectory(targetPath);
                    break;
                case TarEntryType.RegularFile or TarEntryType.V7RegularFile:
                    var parent = Path.GetDirectoryName(targetPath);
                    if (!string.IsNullOrEmpty(parent))
                    {
                        Directory.CreateDirectory(parent);
                    }

                    entry.ExtractToFile(targetPath, overwrite: true);
                    break;
                case TarEntryType.SymbolicLink:
                    var linkTarget = entry.LinkName ?? "";
                    if (Path.IsPathRooted(linkTarget))
                    {
                        throw new InvalidOperationException($"Archive symlink '{entry.Name}' uses an absolute target.");
                    }

                    var linkParent = Path.GetDirectoryName(targetPath) ?? fullDest;
                    var resolvedLink = Path.GetFullPath(Path.Combine(linkParent, linkTarget));
                    if (!resolvedLink.StartsWith(prefix, StringComparison.Ordinal))
                    {
                        throw new InvalidOperationException($"Archive symlink '{entry.Name}' escapes destination directory.");
                    }

                    Directory.CreateDirectory(linkParent);
                    if (File.Exists(targetPath) || Directory.Exists(targetPath))
                    {
                        File.Delete(targetPath);
                    }

                    File.CreateSymbolicLink(targetPath, linkTarget);
                    break;
                case TarEntryType.GlobalExtendedAttributes or TarEntryType.ExtendedAttributes:
                    break;
                default:
                    throw new InvalidOperationException($"Unsupported tar entry type '{entry.EntryType}' for '{entry.Name}'.");
            }
        }
    }

    private void ActivateReleaseSymlink(string targetReleaseDir, string version, string? onlineDeviceId)
    {
        var currentLink = Path.Combine(_runtimeDir, "current");
        var previousLink = Path.Combine(_runtimeDir, "previous");

        var existingTarget = new DirectoryInfo(currentLink).LinkTarget;
        if (File.Exists(Path.Combine(currentLink, "octopus-host")) && existingTarget is not null)
        {
            AtomicReplaceSymlink(previousLink, existingTarget);
        }
        else if (new DirectoryInfo(previousLink).LinkTarget is not null)
        {
            Directory.Delete(previousLink); // The running host is baked; an old previous link is not its fallback.
        }

        // The supervisor can roll back a startup crash; an alive host must still prove its relay identity.
        var pendingPath = Path.Combine(_runtimeDir, CloudHostBootValidation.PendingFile);
        File.WriteAllText(pendingPath, onlineDeviceId is null ? version + "\n" : $"{version}\n{onlineDeviceId}\n");
        try
        {
            AtomicReplaceSymlink(currentLink, targetReleaseDir);
        }
        catch
        {
            File.Delete(pendingPath);
            throw;
        }
    }

    [DllImport("libc", EntryPoint = "rename", SetLastError = true)]
    private static extern int PosixRename(byte[] oldPath, byte[] newPath);

    private static byte[] ToNullTerminatedUtf8(string value)
    {
        var count = System.Text.Encoding.UTF8.GetByteCount(value);
        var bytes = new byte[count + 1];
        System.Text.Encoding.UTF8.GetBytes(value, 0, value.Length, bytes, 0);
        return bytes;
    }

    internal static void AtomicReplaceSymlink(string linkPath, string targetPath)
    {
        var tempLink = $"{linkPath}.next.{Guid.NewGuid():N}";
        TryDeleteSymlinkOrFile(tempLink);
        Directory.CreateSymbolicLink(tempLink, targetPath);
        if (!OperatingSystem.IsWindows())
        {
            if (PosixRename(ToNullTerminatedUtf8(tempLink), ToNullTerminatedUtf8(linkPath)) != 0)
            {
                var errno = Marshal.GetLastPInvokeError();
                TryDeleteSymlinkOrFile(tempLink);
                throw new IOException($"Failed to atomically replace symlink '{linkPath}' (errno={errno}).");
            }

            return;
        }

        if (Directory.Exists(linkPath) || File.Exists(linkPath))
        {
            Directory.Delete(linkPath);
        }

        Directory.Move(tempLink, linkPath);
    }

    private static void TryDeleteSymlinkOrFile(string path)
    {
        try
        {
            if (File.Exists(path)) File.Delete(path);
            else if (Directory.Exists(path)) Directory.Delete(path);
        }
        catch (Exception)
        {
        }
    }

    private void PruneOldReleases()
    {
        var releasesRoot = Path.Combine(_runtimeDir, "releases");
        if (!Directory.Exists(releasesRoot)) return;

        HashSet<string> keep = [with(StringComparer.Ordinal)];
        AddResolvedTarget(keep, Path.Combine(_runtimeDir, "current"));
        AddResolvedTarget(keep, Path.Combine(_runtimeDir, "previous"));

        foreach (var dir in Directory.GetDirectories(releasesRoot))
        {
            var full = Path.GetFullPath(dir);
            if (!keep.Contains(full))
            {
                TryDeleteDirectory(full);
            }
        }
    }

    private static void AddResolvedTarget(HashSet<string> keep, string linkPath)
    {
        try
        {
            var info = new DirectoryInfo(linkPath);
            if (!string.IsNullOrWhiteSpace(info.LinkTarget))
            {
                var resolved = Path.IsPathRooted(info.LinkTarget)
                    ? Path.GetFullPath(info.LinkTarget)
                    : Path.GetFullPath(Path.Combine(Path.GetDirectoryName(linkPath) ?? ".", info.LinkTarget));
                keep.Add(resolved);
            }
        }
        catch (Exception)
        {
        }
    }

    private static void EnsureExecutable(string path)
    {
        if (OperatingSystem.IsWindows()) return;
        File.SetUnixFileMode(
            path,
            UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute
            | UnixFileMode.GroupRead | UnixFileMode.GroupExecute
            | UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
    }

    internal static string ResolveCurrentVersion()
    {
        var baseDirVersionFile = Path.Combine(AppContext.BaseDirectory, "version.txt");
        if (File.Exists(baseDirVersionFile))
        {
            var text = File.ReadAllText(baseDirVersionFile).Trim();
            if (!string.IsNullOrWhiteSpace(text))
            {
                return StripBuildMetadata(text);
            }
        }

        var infoVersion = typeof(CloudHostUpdater).Assembly
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        if (!string.IsNullOrWhiteSpace(infoVersion))
        {
            return StripBuildMetadata(infoVersion);
        }

        return typeof(CloudHostUpdater).Assembly.GetName().Version?.ToString(3) ?? "1.0.0";
    }

    private static string StripBuildMetadata(string version)
    {
        var trimmed = version.Trim();
        if (trimmed.StartsWith('v'))
        {
            trimmed = trimmed[1..];
        }

        var plus = trimmed.IndexOf('+');
        return plus >= 0 ? trimmed[..plus] : trimmed;
    }

    internal static string ResolveCurrentHostArch() =>
        RuntimeInformation.ProcessArchitecture switch
        {
            Architecture.Arm64 => "arm64",
            _ => "x64",
        };

    internal static string? NormalizeHostArch(string? arch) =>
        arch?.Trim().ToLowerInvariant() switch
        {
            "x64" or "amd64" or "x86_64" => "x64",
            "arm64" or "aarch64" => "arm64",
            _ => null,
        };

    /// <summary>
    /// Guards against applying a mismatched-architecture ELF binary (e.g. an x64 hot-update archive pushed to an arm64
    /// container). Non-ELF files (e.g. shell-script stubs in unit tests) are allowed through unchanged.
    /// </summary>
    internal static bool IsCompatibleElfArchitecture(string binaryPath, string expectedHostArch, out string detectedArch)
    {
        detectedArch = expectedHostArch;
        Span<byte> header = stackalloc byte[20];
        using (var fs = File.OpenRead(binaryPath))
        {
            var read = fs.Read(header);
            if (read < 20)
            {
                return true;
            }
        }

        // Check ELF magic: 0x7F 'E' 'L' 'F'
        if (header[0] != 0x7F || header[1] != (byte)'E' || header[2] != (byte)'L' || header[3] != (byte)'F')
        {
            return true;
        }

        // ELFDATA2LSB (1) = little-endian, ELFDATA2MSB (2) = big-endian; e_machine is at offset 18..19.
        var machine = header[5] == 2
            ? (ushort)((header[18] << 8) | header[19])
            : (ushort)(header[18] | (header[19] << 8));

        detectedArch = machine switch
        {
            0x003E => "x64",   // EM_X86_64
            0x00B7 => "arm64", // EM_AARCH64
            _ => $"elf_{machine:x4}",
        };
        return string.Equals(detectedArch, expectedHostArch, StringComparison.Ordinal);
    }

    private static string? ResolveBaseImageVersion()
    {
        var fromEnv = Environment.GetEnvironmentVariable("OCTOPUS_BASE_IMAGE_VERSION")?.Trim();
        if (!string.IsNullOrWhiteSpace(fromEnv)) return fromEnv;

        const string markerPath = "/etc/octopus-base-image-version";
        if (File.Exists(markerPath))
        {
            try
            {
                var text = File.ReadAllText(markerPath).Trim();
                if (!string.IsNullOrWhiteSpace(text)) return text;
            }
            catch (IOException)
            {
            }
        }

        return null;
    }

    private static void TryDeleteFile(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return;
        try
        {
            if (File.Exists(path)) File.Delete(path);
        }
        catch (Exception)
        {
        }
    }

    private static void TryDeleteDirectory(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return;
        try
        {
            if (Directory.Exists(path)) Directory.Delete(path, recursive: true);
        }
        catch (Exception)
        {
        }
    }

    public void Dispose()
    {
        if (_ownsHttp)
        {
            _http.Dispose();
        }
        _gate.Dispose();
    }
}
