using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Octopus.Mobile.Demo;
using Octopus.Mobile.Workspace;
using Octopus.Remote.Client;
using Octopus.Remote.Protocol;

namespace Octopus.Mobile.Remote;

// Remote project file browsing, reading, saving, and git working-tree changes for LiveRemoteWorkspace.
public sealed partial class LiveRemoteWorkspace
{
    private const long MaxPreviewFileBytes = 5 * 1024 * 1024;
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);
    private readonly ConcurrentDictionary<(string HostId, string Folder), string> _gitRepositories = new();

    public async Task<IReadOnlyList<RemoteFileEntry>> ListFilesAsync(
        RemoteProject project,
        string? folder = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(project);
        var targetFolder = ResolveProjectPath(project, folder);

        IReadOnlyList<FileEntryMessage> entries = [];
        await WithCapabilityAsync(project.Host, RemoteMethods.CapabilityFiles, async client =>
        {
            entries = await client.ListFolderAsync(targetFolder, cancellationToken).ConfigureAwait(false);
        }, cancellationToken).ConfigureAwait(false);

        return
        [
            .. entries
                .Where(static e => !(e.IsDirectory && string.Equals(e.Name, ".git", StringComparison.Ordinal)))
                .OrderByDescending(static e => e.IsDirectory)
                .ThenBy(static e => e.Name, StringComparer.OrdinalIgnoreCase)
                .Select(static e => new RemoteFileEntry(
                    e.Name,
                    e.Path,
                    e.IsDirectory,
                    SizeBytes: 0,
                    Kind: e.IsDirectory ? RemoteFileKind.Text : DemoWorkspace.DetectFileKind(e.Name))),
        ];
    }

    public async Task<RemoteFileContent> ReadFileAsync(
        RemoteProject project,
        string path,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(project);
        var fullPath = ResolveProjectPath(project, path);
        byte[] bytes = [];

        await WithCapabilityAsync(project.Host, RemoteMethods.CapabilityFiles, async client =>
        {
            bytes = await client.ReadFileAsync(fullPath, MaxPreviewFileBytes, cancellationToken).ConfigureAwait(false);
        }, cancellationToken).ConfigureAwait(false);

        var name = Path.GetFileName(fullPath);
        var detectedKind = DemoWorkspace.DetectFileKind(name);
        var hasNul = bytes.AsSpan(0, Math.Min(bytes.Length, 8000)).Contains((byte)0);

        if (detectedKind is RemoteFileKind.Image or RemoteFileKind.Video || hasNul)
        {
            var effectiveKind = detectedKind is RemoteFileKind.Image or RemoteFileKind.Video
                ? detectedKind
                : RemoteFileKind.Binary;
            return new RemoteFileContent(
                fullPath,
                name,
                effectiveKind,
                Bytes: bytes,
                MimeType: GuessMimeType(name));
        }

        var text = bytes.AsSpan().StartsWith((ReadOnlySpan<byte>)[0xEF, 0xBB, 0xBF])
            ? Encoding.UTF8.GetString(bytes, 3, bytes.Length - 3)
            : Encoding.UTF8.GetString(bytes);

        return new RemoteFileContent(fullPath, name, detectedKind, Text: text);
    }

    public async Task SaveFileAsync(
        RemoteProject project,
        string path,
        string text,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(project);
        var fullPath = ResolveProjectPath(project, path);
        var bytes = Utf8NoBom.GetBytes(text ?? string.Empty);

        await WithCapabilityAsync(project.Host, RemoteMethods.CapabilityFiles,
            client => client.WriteFileAsync(fullPath, bytes, cancellationToken),
            cancellationToken).ConfigureAwait(false);

        RaiseChanged();
    }

    public async Task<IReadOnlyList<RemoteChange>> GetChangesAsync(
        RemoteProject project,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(project);
        var changes = new List<RemoteChange>();

        await WithCapabilityAsync(project.Host, RemoteMethods.CapabilityGit, async client =>
        {
            var root = await ResolveGitRepositoryAsync(client, project.Host.Id, project.Path, cancellationToken).ConfigureAwait(false);
            if (string.IsNullOrEmpty(root))
            {
                return;
            }

            var reply = await CallGitAsync(client, "GetStatusAsync", new LiveGitCallArguments { Root = root }, cancellationToken)
                .ConfigureAwait(false);
            if (reply.Status is not { Changes.Count: > 0 } status)
            {
                return;
            }

            foreach (var item in status.Changes)
            {
                var added = 0;
                var removed = 0;
                var preview = string.Empty;

                if (!item.IsDirectory)
                {
                    try
                    {
                        var diffReply = await CallGitAsync(client, "GetFileDiffAsync", new LiveGitCallArguments
                        {
                            Root = root,
                            Path = item.Path,
                            Flag = item.IsStaged,
                            OriginalPath = item.OriginalPath,
                        }, cancellationToken).ConfigureAwait(false);

                        if (diffReply.Diff is { } diff)
                        {
                            added = diff.Added;
                            removed = diff.Removed;
                            preview = string.Join("\n", diff.Lines.Take(400).Select(static l => l.Kind switch
                            {
                                0 => l.Text,
                                2 => "+" + l.Text,
                                3 => "-" + l.Text,
                                4 => l.Text,
                                _ => " " + l.Text,
                            }));
                        }
                    }
                    catch (Exception e) when (e is IOException or RemoteException or JsonException)
                    {
                    }
                }

                changes.Add(new RemoteChange(
                    item.Path,
                    FormatGitChangeKind(item.Kind),
                    added,
                    removed,
                    preview));
            }
        }, cancellationToken).ConfigureAwait(false);

        return changes;
    }

    private async Task<string?> ResolveGitRepositoryAsync(
        RemoteHostClient client,
        string hostId,
        string folder,
        CancellationToken cancellationToken)
    {
        if (_gitRepositories.TryGetValue((hostId, folder), out var cached))
        {
            return cached;
        }

        var reply = await CallGitAsync(client, "FindRepositoryRootAsync", new LiveGitCallArguments { Root = folder }, cancellationToken)
            .ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(reply.Text))
        {
            return null;
        }

        _gitRepositories[(hostId, folder)] = reply.Text;
        return reply.Text;
    }

    private static async Task<LiveGitCallReply> CallGitAsync(
        RemoteHostClient client,
        string method,
        LiveGitCallArguments arguments,
        CancellationToken cancellationToken)
    {
        var payload = JsonSerializer.Serialize(arguments, LiveRemoteGitJsonContext.Default.LiveGitCallArguments);
        var json = await client.GitAsync(method, payload, cancellationToken).ConfigureAwait(false);
        return JsonSerializer.Deserialize(json, LiveRemoteGitJsonContext.Default.LiveGitCallReply) ?? new LiveGitCallReply();
    }

    private async Task WithCapabilityAsync(
        RemoteHost host,
        string capability,
        Func<RemoteHostClient, Task> action,
        CancellationToken cancellationToken)
    {
        try
        {
            var client = await EnsureClientAsync(host.Id, cancellationToken).ConfigureAwait(false);
            if (!RemoteHello.Shared(client.OwnHello, client.HostHello).Contains(capability))
            {
                throw new IOException($"The host does not support capability '{capability}'.");
            }
            await action(client).WaitAsync(CallTimeout, cancellationToken).ConfigureAwait(false);
        }
        catch (TimeoutException e)
        {
            throw new IOException("The host did not answer in time.", e);
        }
        catch (Exception e) when (e is RemoteException or JsonException or ObjectDisposedException)
        {
            throw new IOException(e.Message, e);
        }
    }

    private static string ResolveProjectPath(RemoteProject project, string? relativeOrAbsolute)
    {
        if (string.IsNullOrWhiteSpace(relativeOrAbsolute))
        {
            return project.Path;
        }

        var trimmed = relativeOrAbsolute.Trim();
        if (trimmed.StartsWith('/') || trimmed.StartsWith("~/", StringComparison.Ordinal)
            || (trimmed.Length >= 2 && trimmed[1] == ':'))
        {
            return trimmed;
        }

        var basePath = project.Path.TrimEnd('/', '\\');
        var separator = basePath.Contains('\\', StringComparison.Ordinal) ? '\\' : '/';
        return $"{basePath}{separator}{trimmed.TrimStart('/', '\\')}";
    }

    private static string FormatGitChangeKind(int kind) => kind switch
    {
        0 => "Modified",
        1 => "Added",
        2 => "Deleted",
        3 => "Renamed",
        4 => "Untracked",
        _ => "Modified",
    };

    private static string? GuessMimeType(string fileName) => Path.GetExtension(fileName).ToLowerInvariant() switch
    {
        ".png" => "image/png",
        ".jpg" or ".jpeg" => "image/jpeg",
        ".gif" => "image/gif",
        ".webp" => "image/webp",
        ".svg" => "image/svg+xml",
        ".mp4" => "video/mp4",
        ".mov" => "video/quicktime",
        ".webm" => "video/webm",
        _ => "application/octet-stream",
    };

    internal sealed class LiveGitCallArguments
    {
        public string Root { get; set; } = string.Empty;
        public string? Path { get; set; }
        public string? OriginalPath { get; set; }
        public bool Flag { get; set; }
    }

    internal sealed class LiveGitCallReply
    {
        public string? Text { get; set; }
        public LiveGitStatusReply? Status { get; set; }
        public LiveGitDiffReply? Diff { get; set; }
    }

    internal sealed class LiveGitStatusReply
    {
        public string? Branch { get; set; }
        public List<LiveGitChangeReply> Changes { get; set; } = [];
    }

    internal sealed class LiveGitChangeReply
    {
        public string Path { get; set; } = string.Empty;
        public string FullPath { get; set; } = string.Empty;
        public int Kind { get; set; }
        public bool IsStaged { get; set; }
        public string? OriginalPath { get; set; }
        public bool IsDirectory { get; set; }
    }

    internal sealed class LiveGitDiffReply
    {
        public int Kind { get; set; }
        public List<LiveGitDiffLineReply> Lines { get; set; } = [];
        public int TotalLines { get; set; }
        public int Added { get; set; }
        public int Removed { get; set; }
    }

    internal sealed class LiveGitDiffLineReply
    {
        public int Kind { get; set; }
        public int? OldNumber { get; set; }
        public int? NewNumber { get; set; }
        public string Text { get; set; } = string.Empty;
    }
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(LiveRemoteWorkspace.LiveGitCallArguments))]
[JsonSerializable(typeof(LiveRemoteWorkspace.LiveGitCallReply))]
internal sealed partial class LiveRemoteGitJsonContext : JsonSerializerContext;
