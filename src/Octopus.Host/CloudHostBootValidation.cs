using System.Security.Cryptography;
using Octopus.Remote.Security;

namespace Octopus.Host;

/// <summary>Validates an activated runtime against the previous host's relay identity, not process uptime.</summary>
internal sealed class CloudHostBootValidation : IDisposable
{
    internal const string PendingFile = "pending-validation";
    private const string LegacyIdentityFile = "use-legacy-identity";
    private static readonly Version ScopedIdentityVersion = new(1, 0, 3058);
    private static readonly TimeSpan RelayDeadline = TimeSpan.FromSeconds(90);
    private readonly Lock _gate = new();
    private readonly string _runtimeDir;
    private readonly bool _useLegacyIdentity;
    private readonly string? _expectedDeviceId;
    private ITimer? _timer;
    private bool _confirmed;
    private bool _rolledBack;

    private CloudHostBootValidation(string runtimeDir, string remoteDirectory, bool useLegacyIdentity, bool isPending, string? expectedDeviceId)
    {
        _runtimeDir = runtimeDir;
        RemoteDirectory = remoteDirectory;
        _useLegacyIdentity = useLegacyIdentity;
        IsPending = isPending;
        _expectedDeviceId = expectedDeviceId;
    }

    public string RemoteDirectory { get; }
    public bool IsPending { get; }

    internal static CloudHostBootValidation Load(
        string runtimeDir, string bakedDirectory, string version, string remoteDirectory, string? previousDataDirectory)
    {
        var pendingPath = Path.Combine(runtimeDir, PendingFile);
        var pending = File.Exists(pendingPath) ? File.ReadAllLines(pendingPath) : [];
        var isPending = pending.Length > 0 && string.Equals(pending[0], version, StringComparison.Ordinal);
        var expectedDeviceId = isPending && pending.Length > 1 ? pending[1] : null;
        var legacyRemote = string.IsNullOrWhiteSpace(previousDataDirectory)
            ? null : Path.Combine(Path.GetFullPath(previousDataDirectory), "remote");
        var useLegacy = legacyRemote is not null && File.Exists(Path.Combine(runtimeDir, LegacyIdentityFile));

        // The old updater only wrote a version. Recover the previous binary's identity directory before services
        // load any key/session. Keep using that same directory so a refresh during the trial also survives rollback.
        if (isPending && expectedDeviceId is null && legacyRemote is not null && !useLegacy)
        {
            var previous = Path.Combine(runtimeDir, "previous");
            var previousVersion = Path.Combine(File.Exists(Path.Combine(previous, "octopus-host")) ? previous : bakedDirectory, "version.txt");
            useLegacy = File.Exists(previousVersion)
                && Version.TryParse(File.ReadAllText(previousVersion).Trim().TrimStart('v'), out var sourceVersion)
                && sourceVersion < ScopedIdentityVersion;
        }

        var activeRemote = useLegacy && legacyRemote is not null ? legacyRemote : remoteDirectory;
        if (isPending && expectedDeviceId is null)
        {
            expectedDeviceId = ReadDeviceId(activeRemote);
        }

        return new CloudHostBootValidation(runtimeDir, activeRemote, useLegacy, isPending, expectedDeviceId);
    }

    private static string? ReadDeviceId(string remoteDirectory)
    {
        try
        {
            using var identity = DeviceIdentity.Import(Convert.FromBase64String(File.ReadAllText(Path.Combine(remoteDirectory, "device.key"))));
            return identity.Id;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or FormatException or CryptographicException)
        {
            return null;
        }
    }

    public void Start(Action restart, TimeProvider? timeProvider = null, TimeSpan? timeout = null)
    {
        if (!IsPending) return;
        _timer = (timeProvider ?? TimeProvider.System).CreateTimer(
            _ => RollBackIfUnconfirmed(restart), null, timeout ?? RelayDeadline, Timeout.InfiniteTimeSpan);
    }

    public bool ConfirmOnline(string? deviceId)
    {
        lock (_gate)
        {
            if (!IsPending || _confirmed) return true;
            if (_rolledBack || _expectedDeviceId is null || !string.Equals(deviceId, _expectedDeviceId, StringComparison.Ordinal)) return false;

            try
            {
                // Both binaries continue to use the same session rather than making a stale copy of a rotating token.
                if (_useLegacyIdentity)
                {
                    File.WriteAllText(Path.Combine(_runtimeDir, LegacyIdentityFile), "1\n");
                }
                File.Delete(Path.Combine(_runtimeDir, PendingFile));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Console.Error.WriteLine($"[octopus-host] failed to confirm hot-update boot: {ex.Message}");
                return false;
            }
            _confirmed = true;
            Console.WriteLine("[octopus-host] hot-update confirmed: original device reconnected to the relay.");
            return true;
        }
    }

    private void RollBackIfUnconfirmed(Action restart)
    {
        lock (_gate)
        {
            if (_confirmed || _rolledBack) return;
            try
            {
                var current = Path.Combine(_runtimeDir, "current");
                var previous = Path.Combine(_runtimeDir, "previous");
                if (File.Exists(Path.Combine(previous, "octopus-host")) && new DirectoryInfo(previous).LinkTarget is { } target)
                {
                    CloudHostUpdater.AtomicReplaceSymlink(current, target);
                }
                else if (new DirectoryInfo(current).LinkTarget is not null)
                {
                    Directory.Delete(current); // Remove only the symlink, so the supervisor selects the baked host.
                }
                File.Delete(Path.Combine(_runtimeDir, PendingFile));
                _rolledBack = true;
                Console.Error.WriteLine("[octopus-host] rolled back hot update: original device did not reconnect to the relay in time.");
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Console.Error.WriteLine($"[octopus-host] hot-update rollback failed: {ex.Message}");
                return;
            }
        }
        restart();
    }

    public void Dispose() => _timer?.Dispose();
}
