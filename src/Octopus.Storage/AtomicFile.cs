using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Octopus.Platform.Unix;

namespace Octopus.Storage;

/// <summary>Crash-safe file helpers: write to a temp file, then replace.</summary>
internal static class AtomicFile
{
    private static readonly UTF8Encoding Utf8NoBom = new(false);

    public static void WriteAllText(string path, string text, bool privateMode = true)
    {
        WriteTempAndReplace(path, privateMode, stream =>
        {
            using var writer = new StreamWriter(stream, Utf8NoBom, bufferSize: 65536, leaveOpen: true);
            writer.Write(text);
            writer.Flush();
        });
    }

    /// <summary>Writes raw bytes to a crash-safe temp file and atomically replaces <paramref name="path"/>.</summary>
    public static void WriteAllBytes(string path, ReadOnlySpan<byte> bytes, bool privateMode = true)
    {
        var fullPath = Path.GetFullPath(path);
        var directory = Path.GetDirectoryName(fullPath)!;
        if (privateMode)
        {
            UnixFile.EnsurePrivateDirectory(directory);
        }
        else
        {
            Directory.CreateDirectory(directory);
        }

        var temp = Path.Combine(directory, $".{Path.GetFileName(fullPath)}.{Guid.NewGuid():N}.tmp");
        try
        {
            using (var stream = new FileStream(temp, CreateTempStreamOptions(privateMode)))
            {
                stream.Write(bytes);
                stream.Flush(flushToDisk: true);
            }
            FinalizeAtomicReplace(temp, fullPath);
        }
        catch
        {
            try { File.Delete(temp); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            throw;
        }
    }

    /// <summary>Streams JSON directly to a crash-safe temp file without allocating a giant intermediate string or UTF-8 byte array.</summary>
    public static void WriteJson<T>(string path, T value, JsonTypeInfo<T> typeInfo, bool privateMode = true)
    {
        WriteTempAndReplace(path, privateMode, stream => JsonSerializer.Serialize(stream, value, typeInfo));
    }

    private static void WriteTempAndReplace(string path, bool privateMode, Action<FileStream> write)
    {
        var fullPath = Path.GetFullPath(path);
        var directory = Path.GetDirectoryName(fullPath)!;
        if (privateMode)
        {
            UnixFile.EnsurePrivateDirectory(directory);
        }
        else
        {
            Directory.CreateDirectory(directory);
        }

        var temp = Path.Combine(directory, $".{Path.GetFileName(fullPath)}.{Guid.NewGuid():N}.tmp");
        try
        {
            using (var stream = new FileStream(temp, CreateTempStreamOptions(privateMode)))
            {
                write(stream);
                stream.Flush(flushToDisk: true);
            }
            FinalizeAtomicReplace(temp, fullPath);
        }
        catch
        {
            try { File.Delete(temp); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            throw;
        }
    }

    private static FileStreamOptions CreateTempStreamOptions(bool privateMode)
    {
        var options = new FileStreamOptions
        {
            Mode = FileMode.CreateNew,
            Access = FileAccess.Write,
            Share = FileShare.None,
            BufferSize = 65536,
        };
        if (privateMode && !OperatingSystem.IsWindows())
        {
            options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        }
        return options;
    }

    private static void FinalizeAtomicReplace(string tempPath, string destinationPath) =>
        // Private temp files are created with FileMode.CreateNew + UnixCreateMode (0600), and File.Move replaces
        // destinationPath atomically with that inode (preserving 0600 without extra chmod/lstat syscalls).
        File.Move(tempPath, destinationPath, overwrite: true);

    public static bool TryReadAllText(string path, out string text)
    {
        try
        {
            text = File.ReadAllText(path);
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            text = "";
            return false;
        }
    }

    /// <summary>Renames a damaged file to <c>name.corrupt-yyyyMMddHHmmss</c> so it is kept for inspection.</summary>
    public static void Quarantine(string path)
    {
        try
        {
            var target = $"{path}.corrupt-{DateTime.Now:yyyyMMddHHmmss}";
            for (var n = 1; File.Exists(target); n++) target = $"{path}.corrupt-{DateTime.Now:yyyyMMddHHmmss}-{n}";
            File.Move(path, target);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
        }
    }
}
