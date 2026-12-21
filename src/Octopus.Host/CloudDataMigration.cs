using System.Text;
using System.Text.Json;
using Octopus.App.Bots;
using Octopus.Core.Bots;
using Octopus.Platform.Unix;
using Octopus.Storage;

namespace Octopus.Host;

/// <summary>
/// Splits cloud host storage into persistent user data (<c>/home/octo/.octopus</c>), machine-scoped device identity
/// (<c>/home/octo/.octopus/machines/&lt;machineId&gt;/remote</c>), and ephemeral container runtime/cache state
/// (<c>/var/lib/octopus</c>). Migrates legacy container-layer user data on hot updates and recovers orphaned
/// <c>~/.octopus/bots/&lt;slug&gt;/bot.json</c> directories whose <c>bots.json</c> registry was lost by a prior reset.
/// </summary>
internal static class CloudDataMigration
{
    internal const string EphemeralContainerStateRoot = "/var/lib/octopus";

    private static readonly string[] PersistentUserFiles =
    [
        "bots.json",
        "bot-groups.json",
        "secrets.json",
        "projects.json",
        "project-schedules.json",
        "settings.json",
        "providers.json",
        "accounts.json",
        "plugins.json",
        "sandboxes.json",
        ".cloud-defaults-applied",
    ];

    private static readonly string[] PersistentUserDirectories =
    [
        "bot-groups",
        "bot-channels",
        "accounts",
        "agents",
        "memory",
        "provider-homes",
        "plugins",
        "plugin-data",
        "project-icons",
        "stats",
    ];

    private static readonly string[] RemoteIdentityEntries =
    [
        "device.key",
        "relay.session",
        "access-password",
        "devices.json",
        "hosts.json",
        "llm-grants.tsv",
    ];

    internal sealed record ResolvedCloudPaths(
        string DataDirectory,
        string CacheDirectory,
        string RemoteDirectory,
        string StateDirectory,
        string? LegacyContainerDataDirectory);

    public static ResolvedCloudPaths ResolvePaths(CloudHostOptions options, string? homeDirectory = null)
    {
        var home = string.IsNullOrWhiteSpace(homeDirectory)
            ? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)
            : homeDirectory;
        var defaultPersistentData = string.IsNullOrWhiteSpace(home)
            ? EphemeralContainerStateRoot
            : Path.Combine(home, ".octopus");

        var rawData = options.DataDirectory?.Trim();
        var rawState = options.StateDirectory?.Trim();
        var isLegacyContainerEnv = !string.IsNullOrWhiteSpace(options.MachineId)
            && string.IsNullOrWhiteSpace(rawState)
            && string.Equals(
                Path.TrimEndingDirectorySeparator(rawData ?? ""),
                EphemeralContainerStateRoot,
                StringComparison.Ordinal);

        string dataDir;
        string stateDir;
        string? legacyContainerDir = null;

        if (isLegacyContainerEnv)
        {
            // Existing containers upgraded via hot-update still carry OCTOPUS_DATA_DIR=/var/lib/octopus in their
            // frozen Docker env. Redirect persistent user data onto the mounted home volume and migrate in place.
            dataDir = Path.GetFullPath(defaultPersistentData);
            stateDir = EphemeralContainerStateRoot;
            legacyContainerDir = EphemeralContainerStateRoot;
        }
        else if (!string.IsNullOrWhiteSpace(rawData))
        {
            dataDir = Path.GetFullPath(rawData);
            stateDir = string.IsNullOrWhiteSpace(rawState) ? dataDir : Path.GetFullPath(rawState);
            if (!string.Equals(stateDir, dataDir, StringComparison.Ordinal))
            {
                legacyContainerDir = stateDir;
            }
        }
        else
        {
            dataDir = Path.GetFullPath(defaultPersistentData);
            stateDir = string.IsNullOrWhiteSpace(rawState) ? dataDir : Path.GetFullPath(rawState);
            if (!string.Equals(stateDir, dataDir, StringComparison.Ordinal))
            {
                legacyContainerDir = stateDir;
            }
        }

        var cacheDir = Path.Combine(stateDir, "cache");
        string remoteDir;
        if (!string.IsNullOrWhiteSpace(options.IdentityDirectory))
        {
            remoteDir = Path.GetFullPath(options.IdentityDirectory.Trim());
        }
        else if (!string.IsNullOrWhiteSpace(options.MachineId))
        {
            // Scoping device identity by machineId preserves DeviceId across base-image upgrades, resets, and
            // cross-node cold wakes for the same machine, while isolating a newly created machine that reuses an old volume.
            remoteDir = Path.Combine(dataDir, "machines", SanitizeSegment(options.MachineId), "remote");
        }
        else
        {
            remoteDir = Path.Combine(dataDir, "remote");
        }

        return new ResolvedCloudPaths(dataDir, cacheDir, remoteDir, stateDir, legacyContainerDir);
    }

    /// <summary>
    /// Idempotently copies persistent user data from a legacy ephemeral container directory (<c>/var/lib/octopus</c>)
    /// into the persistent volume (<c>/home/octo/.octopus</c>) and migrates existing remote identity files into
    /// <paramref name="resolved"/>.<see cref="ResolvedCloudPaths.RemoteDirectory"/> without overwriting newer files.
    /// </summary>
    public static int MigrateLegacyDataIfNeeded(ResolvedCloudPaths resolved)
    {
        var migratedCount = 0;
        UnixFile.EnsurePrivateDirectory(resolved.DataDirectory);
        UnixFile.EnsurePrivateDirectory(resolved.RemoteDirectory);

        if (!string.IsNullOrWhiteSpace(resolved.LegacyContainerDataDirectory)
            && Directory.Exists(resolved.LegacyContainerDataDirectory)
            && !string.Equals(resolved.LegacyContainerDataDirectory, resolved.DataDirectory, StringComparison.Ordinal))
        {
            foreach (var fileName in PersistentUserFiles)
            {
                var source = Path.Combine(resolved.LegacyContainerDataDirectory, fileName);
                var destination = Path.Combine(resolved.DataDirectory, fileName);
                if (CopyFileIfMissing(source, destination))
                {
                    migratedCount++;
                }
            }

            foreach (var dirName in PersistentUserDirectories)
            {
                var source = Path.Combine(resolved.LegacyContainerDataDirectory, dirName);
                var destination = Path.Combine(resolved.DataDirectory, dirName);
                migratedCount += CopyDirectoryMissingFiles(source, destination);
            }
        }

        // Preserve live device identity on hot-update / legacy upgrade when machine-scoped remoteDir is still empty.
        var targetDeviceKey = Path.Combine(resolved.RemoteDirectory, "device.key");
        if (!File.Exists(targetDeviceKey))
        {
            var candidates = new List<string>();
            if (!string.IsNullOrWhiteSpace(resolved.LegacyContainerDataDirectory))
            {
                candidates.Add(Path.Combine(resolved.LegacyContainerDataDirectory, "remote"));
            }
            candidates.Add(Path.Combine(resolved.DataDirectory, "remote"));

            foreach (var candidateDir in candidates)
            {
                if (string.Equals(candidateDir, resolved.RemoteDirectory, StringComparison.Ordinal)
                    || !File.Exists(Path.Combine(candidateDir, "device.key")))
                {
                    continue;
                }

                foreach (var entry in RemoteIdentityEntries)
                {
                    if (CopyFileIfMissing(Path.Combine(candidateDir, entry), Path.Combine(resolved.RemoteDirectory, entry)))
                    {
                        migratedCount++;
                    }
                }

                migratedCount += CopyDirectoryMissingFiles(
                    Path.Combine(candidateDir, "group-sessions"),
                    Path.Combine(resolved.RemoteDirectory, "group-sessions"));
                break;
            }
        }

        return migratedCount;
    }

    /// <summary>
    /// Scans <c>~/.octopus/bots/*/bot.json</c> and re-registers any valid bot home directory whose record is missing
    /// from <see cref="IBotStore"/> (for example after a prior container rebuild wiped an ephemeral <c>bots.json</c>).
    /// Recovery only runs when the registry itself was lost: when <paramref name="registryFileExisted"/> is true the
    /// bots document survived, so any missing entries are deliberate user deletions and must stay deleted.
    /// </summary>
    public static int RecoverOrphanedBotHomes(IBotStore store, BotHomeManager homeManager, bool registryFileExisted)
    {
        if (registryFileExisted)
        {
            return 0;
        }

        var botsRoot = homeManager.BotsRootDirectory;
        if (!Directory.Exists(botsRoot))
        {
            return 0;
        }

        var manifests = new List<(string FolderName, BotHomeManifest Manifest)>();
        try
        {
            foreach (var dir in Directory.EnumerateDirectories(botsRoot))
            {
                var manifestPath = Path.Combine(dir, "bot.json");
                if (!File.Exists(manifestPath))
                {
                    continue;
                }

                try
                {
                    var json = File.ReadAllText(manifestPath, Encoding.UTF8);
                    var manifest = JsonSerializer.Deserialize(json, OctopusJsonContext.FileTypeInfo<BotHomeManifest>());
                    if (manifest is null || string.IsNullOrWhiteSpace(manifest.Name))
                    {
                        continue;
                    }
                    manifests.Add((Path.GetFileName(dir), manifest));
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException)
                {
                }
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return 0;
        }

        if (manifests.Count == 0)
        {
            return 0;
        }

        var recovered = 0;
        store.Update(doc =>
        {
            var existingIds = new HashSet<string>(doc.Bots.Select(b => b.Id), StringComparer.Ordinal);
            var existingSlugs = new HashSet<string>(doc.Bots.Select(b => b.Slug), StringComparer.OrdinalIgnoreCase);

            foreach (var (folderName, manifest) in manifests)
            {
                var slug = !string.IsNullOrWhiteSpace(manifest.Slug) ? manifest.Slug.Trim() : folderName;
                var id = !string.IsNullOrWhiteSpace(manifest.Id) ? manifest.Id.Trim() : Guid.NewGuid().ToString("N");
                if (existingIds.Contains(id) || existingSlugs.Contains(slug))
                {
                    continue;
                }

                var now = manifest.CreatedAt == default ? DateTimeOffset.UtcNow : manifest.CreatedAt;
                var bot = new BotDefinition
                {
                    Id = id,
                    Name = manifest.Name.Trim(),
                    Slug = slug,
                    AgentId = string.IsNullOrWhiteSpace(manifest.AgentId) ? "claude" : manifest.AgentId.Trim(),
                    Model = string.IsNullOrWhiteSpace(manifest.Model) ? null : manifest.Model.Trim(),
                    HostDeviceKey = "local",
                    Color = string.IsNullOrWhiteSpace(manifest.Color) ? "#2563EB" : manifest.Color.Trim(),
                    IsPaused = manifest.IsPaused,
                    HomeChatId = string.IsNullOrWhiteSpace(manifest.HomeChatId) ? null : manifest.HomeChatId.Trim(),
                    CreatedAt = now,
                };
                doc.Bots.Add(bot);
                existingIds.Add(bot.Id);
                existingSlugs.Add(bot.Slug);
                recovered++;
            }
        });

        return recovered;
    }

    private static bool CopyFileIfMissing(string source, string destination)
    {
        if (!File.Exists(source) || File.Exists(destination))
        {
            return false;
        }

        try
        {
            var parent = Path.GetDirectoryName(destination);
            if (!string.IsNullOrEmpty(parent))
            {
                Directory.CreateDirectory(parent);
            }
            var temp = destination + ".migtmp";
            File.Copy(source, temp, overwrite: true);
            if (!OperatingSystem.IsWindows())
            {
                UnixFile.StripGroupAndOtherPermissions(temp);
            }
            File.Move(temp, destination, overwrite: false);
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static int CopyDirectoryMissingFiles(string sourceDir, string destinationDir)
    {
        if (!Directory.Exists(sourceDir))
        {
            return 0;
        }

        var copied = 0;
        try
        {
            Directory.CreateDirectory(destinationDir);
            foreach (var file in Directory.EnumerateFiles(sourceDir, "*", SearchOption.AllDirectories))
            {
                var relative = Path.GetRelativePath(sourceDir, file);
                var target = Path.Combine(destinationDir, relative);
                if (CopyFileIfMissing(file, target))
                {
                    copied++;
                }
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
        }
        return copied;
    }

    private static string SanitizeSegment(string value)
    {
        var sb = new StringBuilder(value.Length);
        foreach (var ch in value.Trim())
        {
            sb.Append(char.IsLetterOrDigit(ch) || ch is '-' or '_' ? ch : '_');
        }
        return sb.Length == 0 ? "default" : sb.ToString();
    }
}
