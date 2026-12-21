using System.Text.Json;
using Octopus.Core.Agents;
using Octopus.Core.Mcp;
using Octopus.Core.Settings;
using Octopus.Platform;
using Octopus.Platform.Unix;

namespace Octopus.Storage;

/// <summary>
/// Stores settings in <c>&lt;DataDirectory&gt;/settings.json</c> and keeps MCP credentials in <see cref="ISecretStore"/>
/// when available. <see cref="Update"/> changes <see cref="Current"/> at once; the file is written a moment later on a
/// pool thread, so a spinner or a typed number does not wait on the disk at every step. <see cref="Flush"/> (and
/// disposing) writes a pending change now. Write failures are recorded in <see cref="LastError"/>, never thrown.
/// </summary>
public sealed class JsonSettingsStore(IAppPaths paths, ISecretStore? secrets = null) : ISettingsStore, IDisposable
{
    /// <summary>How long the file waits after a change; the changes made within it are written once.</summary>
    private static readonly TimeSpan WriteDelay = TimeSpan.FromMilliseconds(400);
    private const int MaxSecretStoreConcurrency = 8;

    private readonly string _path = Path.Combine(paths.DataDirectory, "settings.json");
    /// <summary>Guards <see cref="Current"/>, the pending flag and the timer.</summary>
    private readonly Lock _gate = new();
    /// <summary>One write at a time; each takes the latest settings once it holds this, so writes never land out of order.</summary>
    private readonly Lock _writeGate = new();
    private readonly Dictionary<string, string> _syncedSecretValues = new(StringComparer.Ordinal);
    private Timer? _timer;
    private bool _dirty;
    private bool _disposed;
    private HashSet<string> _persistedSecretKeys = new(StringComparer.Ordinal);

    public AppSettingsModel Current { get; private set; } = new();

    /// <summary>The last failure to write the file; null when the last write succeeded.</summary>
    public Exception? LastError { get; private set; }

    public event EventHandler? Changed;

    public void Load()
    {
        // A change not on disk yet would otherwise be lost to the older file.
        Flush();
        AppSettingsModel loaded;
        HashSet<string> activeSecretKeys;
        lock (_writeGate)
        {
            _syncedSecretValues.Clear();
            (loaded, activeSecretKeys) = ReadAndMigrate();
        }
        lock (_gate)
        {
            Current = loaded;
            _persistedSecretKeys = activeSecretKeys;
        }
        Changed?.Invoke(this, EventArgs.Empty);
    }

    public void Update(Action<AppSettingsModel> mutate) => UpdateCore(mutate, notify: true);

    public void UpdateQuiet(Action<AppSettingsModel> mutate) => UpdateCore(mutate, notify: false);

    private void UpdateCore(Action<AppSettingsModel> mutate, bool notify)
    {
        var writeNow = false;
        lock (_gate)
        {
            mutate(Current);
            Current = SettingsNormalizer.Normalize(Current);
            _dirty = true;
            if (_disposed)
            {
                // No timer any more (the app is ending): the change goes to disk right away.
                writeNow = true;
            }
            else
            {
                _timer ??= new Timer(_ => WritePending());
                _timer.Change(WriteDelay, Timeout.InfiniteTimeSpan);
            }
        }
        if (writeNow)
        {
            WritePending();
        }
        if (notify)
        {
            Changed?.Invoke(this, EventArgs.Empty);
        }
    }

    public void Flush()
    {
        lock (_gate)
        {
            _timer?.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        }
        WritePending();
    }

    /// <summary>Writes a pending change. The container disposes the store at the end of the app (AppHost.Reset).</summary>
    public void Dispose()
    {
        lock (_gate)
        {
            _disposed = true;
            _timer?.Dispose();
            _timer = null;
        }
        WritePending();
    }

    private void WritePending()
    {
        lock (_writeGate)
        {
            byte[] utf8;
            while (true)
            {
                List<McpServerRecord>? diskServers = null;
                List<AcpMcpServerConfig>? diskAcpServers = null;
                HashSet<string>? previouslyPersisted = null;
                lock (_gate)
                {
                    if (!_dirty)
                    {
                        return;
                    }
                    _dirty = false;
                    var hasMcpWork = Current.Agents.McpServers.Count > 0
                        || Current.Agents.AcpMcpServers.Count > 0
                        || _persistedSecretKeys.Count > 0;
                    if (!hasMcpWork)
                    {
                        // Under the gate: Update mutates the same object.
                        utf8 = JsonSerializer.SerializeToUtf8Bytes(Current, OctopusJsonContext.FileTypeInfo<AppSettingsModel>());
                        break;
                    }

                    // Clone only the MCP lists under _gate so secret-store I/O runs unlocked without
                    // serializing and deserializing the entire settings document twice.
                    diskServers = [with(capacity: Current.Agents.McpServers.Count)];
                    foreach (var s in Current.Agents.McpServers)
                    {
                        diskServers.Add(s.Clone());
                    }
                    diskAcpServers = [with(capacity: Current.Agents.AcpMcpServers.Count)];
                    foreach (var s in Current.Agents.AcpMcpServers)
                    {
                        diskAcpServers.Add(CloneAcpServer(s));
                    }
                    previouslyPersisted = new HashSet<string>(_persistedSecretKeys, StringComparer.Ordinal);
                }

                ProtectMcpListsForDisk(diskServers, diskAcpServers, previouslyPersisted, out var nextPersisted);

                lock (_gate)
                {
                    _persistedSecretKeys = nextPersisted;
                    if (_dirty)
                    {
                        // Another Update() arrived during secret-store I/O; re-snapshot to keep disk consistent.
                        continue;
                    }

                    // Build a shallow wrapper around Current so concurrent readers of Current never observe placeholders.
                    var diskAgents = Current.Agents.ShallowClone();
                    diskAgents.McpServers = diskServers;
                    diskAgents.AcpMcpServers = diskAcpServers;
                    var diskModel = Current.ShallowClone();
                    diskModel.Agents = diskAgents;
                    utf8 = JsonSerializer.SerializeToUtf8Bytes(diskModel, OctopusJsonContext.FileTypeInfo<AppSettingsModel>());
                    break;
                }
            }

            try
            {
                AtomicFile.WriteAllBytes(_path, utf8);
                LastError = null;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or NotSupportedException)
            {
                LastError = e;
                // Tried again by the next change or flush.
                lock (_gate)
                {
                    _dirty = true;
                }
            }
        }
    }

    private (AppSettingsModel Model, HashSet<string> ActiveSecretKeys) ReadAndMigrate()
    {
        HashSet<string> emptyKeys = [with(StringComparer.Ordinal)];
        if (!File.Exists(_path)) return (new AppSettingsModel(), emptyKeys);

        try
        {
            UnixFile.StripGroupAndOtherPermissions(_path);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
        }

        if (!AtomicFile.TryReadAllText(_path, out var text)) return (new AppSettingsModel(), emptyKeys);

        AppSettingsModel model;
        try
        {
            var settings = JsonSerializer.Deserialize(text, OctopusJsonContext.FileTypeInfo<AppSettingsModel>());
            model = SettingsNormalizer.Normalize(settings);
        }
        catch (JsonException)
        {
            AtomicFile.Quarantine(_path);
            return (new AppSettingsModel(), emptyKeys);
        }

        var migratedLayout = false;
        if (!model.Layout.StatusBarDefaultMigrated)
        {
            model.Layout.StatusBarDefaultMigrated = true;
            if (model.Layout.ShowStatusBar
                && (string.Equals(model.Layout.Preset, WorkbenchLayoutPresets.Classic, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(model.Layout.Preset, WorkbenchLayoutPresets.Codex, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(model.Layout.Preset, WorkbenchLayoutPresets.Focus, StringComparison.OrdinalIgnoreCase)))
            {
                model.Layout.ShowStatusBar = false;
            }
            migratedLayout = true;
        }

        if (model.Agents.McpServers.Count == 0 && model.Agents.AcpMcpServers.Count == 0)
        {
            if (migratedLayout)
            {
                try
                {
                    var migratedBytes = JsonSerializer.SerializeToUtf8Bytes(model, OctopusJsonContext.FileTypeInfo<AppSettingsModel>());
                    AtomicFile.WriteAllBytes(_path, migratedBytes);
                    LastError = null;
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException or NotSupportedException)
                {
                    LastError = e;
                }
            }
            return (model, emptyKeys);
        }

        var diskServers = model.Agents.McpServers.Select(s => s.Clone()).ToList();
        var diskAcpServers = model.Agents.AcpMcpServers.Select(CloneAcpServer).ToList();
        HashSet<string> activeKeys = [with(StringComparer.Ordinal)];
        List<(Dictionary<string, string> MemoryMap, string Key, string SecretName)> pendingGets = [];
        List<(Dictionary<string, string> DiskMap, string Key, string SecretName, string Value)> pendingSets = [];
        var migratedAny = migratedLayout;

        for (var i = 0; i < model.Agents.McpServers.Count; i++)
        {
            var mem = model.Agents.McpServers[i];
            var disk = diskServers[i];
            CollectMapWork(mem.Env, disk.Env, k => McpSecretReference.SecretNameForServerEnv(mem.Id, k), activeKeys, pendingGets, pendingSets);
            CollectMapWork(mem.Headers, disk.Headers, k => McpSecretReference.SecretNameForServerHeader(mem.Id, k), activeKeys, pendingGets, pendingSets);
        }

        for (var i = 0; i < model.Agents.AcpMcpServers.Count; i++)
        {
            var mem = model.Agents.AcpMcpServers[i];
            var disk = diskAcpServers[i];
            var serverKey = AcpServerKey(mem, i);
            CollectMapWork(mem.Env, disk.Env, k => McpSecretReference.SecretNameForAcpEnv(serverKey, k), activeKeys, pendingGets, pendingSets);
            CollectMapWork(mem.Headers, disk.Headers, k => McpSecretReference.SecretNameForAcpHeader(serverKey, k), activeKeys, pendingGets, pendingSets);
        }

        if (pendingGets.Count > 0 || pendingSets.Count > 0)
        {
            RunSecretStoreSync(async () =>
            {
                if (pendingGets.Count > 0)
                {
                    await HydrateSecretsAsync(pendingGets).ConfigureAwait(false);
                }

                if (pendingSets.Count > 0
                    && await MigrateSecretsAsync(pendingSets, activeKeys).ConfigureAwait(false))
                {
                    migratedAny = true;
                }
            });
        }

        if (migratedAny)
        {
            var memServers = model.Agents.McpServers;
            var memAcp = model.Agents.AcpMcpServers;
            model.Agents.McpServers = diskServers;
            model.Agents.AcpMcpServers = diskAcpServers;
            var migratedBytes = JsonSerializer.SerializeToUtf8Bytes(model, OctopusJsonContext.FileTypeInfo<AppSettingsModel>());
            model.Agents.McpServers = memServers;
            model.Agents.AcpMcpServers = memAcp;
            try
            {
                AtomicFile.WriteAllBytes(_path, migratedBytes);
                LastError = null;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or NotSupportedException)
            {
                LastError = e;
            }
        }

        return (model, activeKeys);
    }

    private void ProtectMcpListsForDisk(
        List<McpServerRecord> mcpServers,
        List<AcpMcpServerConfig> acpMcpServers,
        HashSet<string> previouslyPersisted,
        out HashSet<string> nextPersisted)
    {
        HashSet<string> activeKeys = [with(StringComparer.Ordinal)];
        HashSet<string> failedKeys = [with(StringComparer.Ordinal)];

        RunSecretStoreSync(async () =>
        {
            foreach (var server in mcpServers)
            {
                await ProtectMapForDiskAsync(server.Env, k => McpSecretReference.SecretNameForServerEnv(server.Id, k), activeKeys, failedKeys).ConfigureAwait(false);
                await ProtectMapForDiskAsync(server.Headers, k => McpSecretReference.SecretNameForServerHeader(server.Id, k), activeKeys, failedKeys).ConfigureAwait(false);
            }

            for (var i = 0; i < acpMcpServers.Count; i++)
            {
                var server = acpMcpServers[i];
                var serverKey = AcpServerKey(server, i);
                await ProtectMapForDiskAsync(server.Env, k => McpSecretReference.SecretNameForAcpEnv(serverKey, k), activeKeys, failedKeys).ConfigureAwait(false);
                await ProtectMapForDiskAsync(server.Headers, k => McpSecretReference.SecretNameForAcpHeader(serverKey, k), activeKeys, failedKeys).ConfigureAwait(false);
            }

            if (secrets is { IsAvailable: true })
            {
                foreach (var oldKey in previouslyPersisted)
                {
                    if (!activeKeys.Contains(oldKey) && !failedKeys.Contains(oldKey))
                    {
                        await TryDeleteSecretAsync(oldKey).ConfigureAwait(false);
                        _syncedSecretValues.Remove(oldKey);
                    }
                }
            }
        });

        nextPersisted = activeKeys;
    }

    private void CollectMapWork(
        Dictionary<string, string> memoryMap,
        Dictionary<string, string> diskMap,
        Func<string, string> secretNameForKey,
        HashSet<string> activeKeys,
        List<(Dictionary<string, string> MemoryMap, string Key, string SecretName)> pendingGets,
        List<(Dictionary<string, string> DiskMap, string Key, string SecretName, string Value)> pendingSets)
    {
        if (diskMap.Count == 0) return;
        foreach (var (key, value) in diskMap)
        {
            if (McpSecretReference.TryParseSecretName(value, out var existingSecretName))
            {
                activeKeys.Add(existingSecretName);
                if (secrets is { IsAvailable: true })
                {
                    pendingGets.Add((memoryMap, key, existingSecretName));
                }
            }
            else if (!string.IsNullOrEmpty(value) && secrets is { IsAvailable: true })
            {
                pendingSets.Add((diskMap, key, secretNameForKey(key), value));
            }
        }
    }

    private async Task HydrateSecretsAsync(List<(Dictionary<string, string> MemoryMap, string Key, string SecretName)> pendingGets)
    {
        if (pendingGets.Count == 1)
        {
            var item = pendingGets[0];
            var resolved = await TryGetSecretAsync(item.SecretName).ConfigureAwait(false);
            if (resolved is not null)
            {
                item.MemoryMap[item.Key] = resolved;
                _syncedSecretValues[item.SecretName] = resolved;
            }
            return;
        }

        // Deduplicate secret names so shared references hit the OS keychain only once.
        HashSet<string> seen = [with(StringComparer.Ordinal)];
        List<string> distinctNames = [with(capacity: pendingGets.Count)];
        foreach (var item in pendingGets)
        {
            if (seen.Add(item.SecretName))
            {
                distinctNames.Add(item.SecretName);
            }
        }

        var values = new string?[distinctNames.Count];
        using var throttle = new SemaphoreSlim(MaxSecretStoreConcurrency, MaxSecretStoreConcurrency);
        var tasks = new Task[distinctNames.Count];
        for (var i = 0; i < distinctNames.Count; i++)
        {
            var index = i;
            var secretName = distinctNames[i];
            tasks[i] = FetchAsync(index, secretName);
        }
        await Task.WhenAll(tasks).ConfigureAwait(false);

        var resolvedByName = new Dictionary<string, string>(distinctNames.Count, StringComparer.Ordinal);
        for (var i = 0; i < distinctNames.Count; i++)
        {
            if (values[i] is { } resolved)
            {
                resolvedByName[distinctNames[i]] = resolved;
                _syncedSecretValues[distinctNames[i]] = resolved;
            }
        }

        foreach (var item in pendingGets)
        {
            if (resolvedByName.TryGetValue(item.SecretName, out var resolved))
            {
                item.MemoryMap[item.Key] = resolved;
            }
        }

        async Task FetchAsync(int index, string secretName)
        {
            await throttle.WaitAsync().ConfigureAwait(false);
            try
            {
                values[index] = await TryGetSecretAsync(secretName).ConfigureAwait(false);
            }
            finally
            {
                throttle.Release();
            }
        }
    }

    private async Task<bool> MigrateSecretsAsync(
        List<(Dictionary<string, string> DiskMap, string Key, string SecretName, string Value)> pendingSets,
        HashSet<string> activeKeys)
    {
        var migrated = false;
        if (pendingSets.Count == 1)
        {
            var item = pendingSets[0];
            if (await TrySetSecretAsync(item.SecretName, item.Value).ConfigureAwait(false))
            {
                _syncedSecretValues[item.SecretName] = item.Value;
                item.DiskMap[item.Key] = McpSecretReference.Prefix + item.SecretName;
                activeKeys.Add(item.SecretName);
                migrated = true;
            }
            return migrated;
        }

        // Preserve exact overwrite order if two entries share the same secret key; otherwise write concurrently.
        HashSet<string> uniqueNames = [with(StringComparer.Ordinal)];
        var hasDuplicates = false;
        foreach (var item in pendingSets)
        {
            if (!uniqueNames.Add(item.SecretName))
            {
                hasDuplicates = true;
                break;
            }
        }

        var succeeded = new bool[pendingSets.Count];
        if (hasDuplicates)
        {
            for (var i = 0; i < pendingSets.Count; i++)
            {
                succeeded[i] = await TrySetSecretAsync(pendingSets[i].SecretName, pendingSets[i].Value).ConfigureAwait(false);
            }
        }
        else
        {
            using var throttle = new SemaphoreSlim(MaxSecretStoreConcurrency, MaxSecretStoreConcurrency);
            var tasks = new Task[pendingSets.Count];
            for (var i = 0; i < pendingSets.Count; i++)
            {
                var index = i;
                var item = pendingSets[i];
                tasks[i] = StoreAsync(index, item.SecretName, item.Value);
            }
            await Task.WhenAll(tasks).ConfigureAwait(false);

            async Task StoreAsync(int index, string secretName, string value)
            {
                await throttle.WaitAsync().ConfigureAwait(false);
                try
                {
                    succeeded[index] = await TrySetSecretAsync(secretName, value).ConfigureAwait(false);
                }
                finally
                {
                    throttle.Release();
                }
            }
        }

        for (var i = 0; i < pendingSets.Count; i++)
        {
            if (!succeeded[i]) continue;
            var item = pendingSets[i];
            _syncedSecretValues[item.SecretName] = item.Value;
            item.DiskMap[item.Key] = McpSecretReference.Prefix + item.SecretName;
            activeKeys.Add(item.SecretName);
            migrated = true;
        }

        return migrated;
    }

    private async Task ProtectMapForDiskAsync(
        Dictionary<string, string> diskMap,
        Func<string, string> secretNameForKey,
        HashSet<string> activeKeys,
        HashSet<string> failedKeys)
    {
        if (diskMap.Count == 0) return;
        List<(string Key, string Value)>? diskUpdates = null;
        foreach (var (key, value) in diskMap)
        {
            if (McpSecretReference.TryParseSecretName(value, out var existingSecretName))
            {
                activeKeys.Add(existingSecretName);
            }
            else if (!string.IsNullOrEmpty(value) && secrets is { IsAvailable: true })
            {
                var secretName = secretNameForKey(key);
                if (_syncedSecretValues.TryGetValue(secretName, out var synced)
                    && string.Equals(synced, value, StringComparison.Ordinal))
                {
                    (diskUpdates ??= []).Add((key, McpSecretReference.Prefix + secretName));
                    activeKeys.Add(secretName);
                }
                else if (await TrySetSecretAsync(secretName, value).ConfigureAwait(false))
                {
                    _syncedSecretValues[secretName] = value;
                    (diskUpdates ??= []).Add((key, McpSecretReference.Prefix + secretName));
                    activeKeys.Add(secretName);
                }
                else
                {
                    _syncedSecretValues.Remove(secretName);
                    failedKeys.Add(secretName);
                }
            }
        }
        if (diskUpdates is not null)
        {
            foreach (var (key, value) in diskUpdates)
            {
                diskMap[key] = value;
            }
        }
    }

    private async Task<string?> TryGetSecretAsync(string secretName)
    {
        try
        {
            return await secrets!.GetAsync(McpSecretReference.SecretServiceName, secretName).ConfigureAwait(false);
        }
        catch (Exception ex) when (IsSecretStoreFailure(ex))
        {
            return null;
        }
    }

    private async Task<bool> TrySetSecretAsync(string secretName, string value)
    {
        try
        {
            await secrets!.SetAsync(McpSecretReference.SecretServiceName, secretName, value).ConfigureAwait(false);
            return true;
        }
        catch (Exception ex) when (IsSecretStoreFailure(ex))
        {
            return false;
        }
    }

    private async Task TryDeleteSecretAsync(string secretName)
    {
        try
        {
            await secrets!.DeleteAsync(McpSecretReference.SecretServiceName, secretName).ConfigureAwait(false);
        }
        catch (Exception ex) when (IsSecretStoreFailure(ex))
        {
        }
    }

    private static bool IsSecretStoreFailure(Exception ex) =>
        ex is not OperationCanceledException and not OutOfMemoryException and not StackOverflowException;

    private static void RunSecretStoreSync(Func<Task> work) =>
        Task.Run(work).GetAwaiter().GetResult();

    private static string AcpServerKey(AcpMcpServerConfig server, int index) =>
        !string.IsNullOrWhiteSpace(server.Name) ? server.Name.Trim() : $"index-{index}";

    private static AcpMcpServerConfig CloneAcpServer(AcpMcpServerConfig server) => new()
    {
        Name = server.Name,
        Transport = server.Transport,
        Command = server.Command,
        Args = [.. server.Args],
        Env = new Dictionary<string, string>(server.Env, StringComparer.Ordinal),
        Url = server.Url,
        Headers = new Dictionary<string, string>(server.Headers, StringComparer.Ordinal),
        Enabled = server.Enabled,
    };
}
