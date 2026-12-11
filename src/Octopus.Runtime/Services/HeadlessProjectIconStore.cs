using Octopus.Platform;

namespace Octopus.Runtime.Services;

/// <summary>
/// Pure-.NET file-backed icon reader for headless hosts (<c>Octopus.Host</c> and CLI daemon): reads project
/// thumbnails and bot avatars stored under <c>&lt;DataDirectory&gt;/project-icons</c> with zero Skia/Avalonia dependencies.
/// </summary>
public interface IHeadlessIconReader
{
    byte[]? ReadBytes(string? fileName);
    bool Exists(string? fileName);
}

public sealed class HeadlessProjectIconReader(IAppPaths paths) : IHeadlessIconReader
{
    public const int MaxStoredBytes = 512 * 1024;

    public string Directory => Path.Combine(paths.DataDirectory, "project-icons");

    public bool Exists(string? fileName)
    {
        if (!IsOwnName(fileName)) return false;
        try
        {
            var info = new FileInfo(Path.Combine(Directory, fileName!));
            return info.Exists && info.Length > 0 && info.Length <= MaxStoredBytes;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    public byte[]? ReadBytes(string? fileName)
    {
        if (!IsOwnName(fileName)) return null;
        var path = Path.Combine(Directory, fileName!);
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists || info.Length == 0 || info.Length > MaxStoredBytes) return null;
            return File.ReadAllBytes(path);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static bool IsOwnName(string? fileName) =>
        !string.IsNullOrWhiteSpace(fileName)
        && fileName.Length <= 128
        && !fileName.Contains("..", StringComparison.Ordinal)
        && fileName.IndexOfAny(['/', '\\', ':', '\0']) < 0;
}
