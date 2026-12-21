namespace Octopus.App.Files;

/// <summary>
/// Atomically writes file contents via a sibling temporary file and <see cref="File.Move(string, string, bool)"/>
/// with symlink resolution, Unix permission preservation, and direct-write fallback when move is blocked.
/// </summary>
internal static class AwAtomicFileWriter
{
    public static async Task WriteAllBytesAsync(string path, byte[] bytes, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        ArgumentNullException.ThrowIfNull(bytes);

        var target = ResolveTargetPath(path);
        var directory = Path.GetDirectoryName(Path.GetFullPath(target));
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        var tempDirectory = string.IsNullOrEmpty(directory) ? "." : directory;
        var tempPath = Path.Combine(tempDirectory, $".{Path.GetFileName(target)}.{Guid.NewGuid():N}.tmp");

        try
        {
            await using (var stream = new FileStream(
                tempPath,
                FileMode.CreateNew,
                FileAccess.Write,
                FileShare.None,
                bufferSize: 4096,
                useAsync: true))
            {
                await stream.WriteAsync(bytes, cancellationToken).ConfigureAwait(false);
                await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
                stream.Flush(flushToDisk: true);
            }

            PreserveUnixPermissions(target, tempPath);
            File.Move(tempPath, target, overwrite: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            TryDeleteTempFile(tempPath);
            // Fall back to direct write if atomic replace is blocked by file locks or directory ACLs.
            await File.WriteAllBytesAsync(target, bytes, cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            TryDeleteTempFile(tempPath);
            throw;
        }
    }

    private static string ResolveTargetPath(string path)
    {
        try
        {
            if (new FileInfo(path).ResolveLinkTarget(returnFinalTarget: true) is { } linked)
            {
                return linked.FullName;
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            // Not a followable link: write directly to the given path.
        }

        return path;
    }

    private static void PreserveUnixPermissions(string sourcePath, string tempPath)
    {
        try
        {
            // PlatformNotSupportedException is caught below so OS branching stays out of feature code.
#pragma warning disable CA1416
            if (File.Exists(sourcePath))
            {
                File.SetUnixFileMode(tempPath, File.GetUnixFileMode(sourcePath));
            }
#pragma warning restore CA1416
        }
        catch (Exception e) when (e is PlatformNotSupportedException or IOException or UnauthorizedAccessException)
        {
            // Windows has no Unix permission bits to preserve.
        }
    }

    private static void TryDeleteTempFile(string tempPath)
    {
        try
        {
            if (File.Exists(tempPath))
            {
                File.Delete(tempPath);
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
        }
    }
}
