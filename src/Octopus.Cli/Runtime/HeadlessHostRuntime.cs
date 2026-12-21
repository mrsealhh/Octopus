using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using Octopus.Remote.Host;
using Octopus.Remote.Protocol;
using Octopus.Remote.Relay;
using Octopus.Remote.Security;
using Octopus.Runtime.Headless;
using Octopus.Storage;

namespace Octopus.Cli.Runtime;

/// <summary>
/// Manages the headless host side for <c>octopus daemon run</c>: device identity, paired devices, access password,
/// optional LAN WebSocket listener, and standing relay connection (design/cli/01 §3 &amp; design/16).
/// </summary>
internal sealed class HeadlessHostRuntime(
    ISettingsStore settings,
    CliIdentityProvider identity,
    CliRelayAccess relay,
    HeadlessHostWorkspace workspace) : IAsyncDisposable
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private RemoteHostService? _service;
    private RelayHostLink? _relayLink;
    private (string Url, string AccountId)? _relayLinkFor;
    private PairedPeerStore? _devices;
    private string? _accessPassword;
    private string? _listenError;
    private bool _trustAccountDevices;
    private int _monitorsStarted;

    public RemoteHostService? Service => _service;
    public PairedPeerStore? Devices => _devices;
    public string? ListenError => _listenError;
    public RelayLinkState? RelayState => _relayLink?.State;
    public string? RelayError => _relayLink is { State: RelayLinkState.Failed } link ? link.Error : null;
    public bool LanEnabled => settings.Current.Remote.LanEnabled;
    public int LanPort => settings.Current.Remote.LanPort > 0 ? settings.Current.Remote.LanPort : 48231;
    public bool TrustAccountDevices => _trustAccountDevices;

    public string DeviceName =>
        string.IsNullOrWhiteSpace(settings.Current.Remote.DeviceName)
            ? $"{Environment.MachineName} (cli)"
            : settings.Current.Remote.DeviceName!.Trim();

    public static HelloMessage BuildHello() => new()
    {
        Protocol = RemoteProtocol.Version,
        MinProtocol = 1,
        MaxProtocol = RemoteProtocol.Version,
        AppVersion = CliBuildInfo.VersionString,
        Capabilities =
        [
            "password-access",
            RemoteMethods.CapabilityWorkspace,
            RemoteMethods.CapabilityFiles,
            RemoteMethods.CapabilityBrowse,
            RemoteMethods.CapabilitySizeRelease,
            RemoteMethods.CapabilitySessionResume,
            RemoteMethods.CapabilityUpload,
            RemoteMethods.CapabilityAcpGui,
            RemoteMethods.CapabilityAcpV2,
            RemoteMethods.CapabilityAcpHistory,
            RemoteMethods.CapabilityAcpInbox,
            RemoteMethods.CapabilitySubagents,
            RemoteMethods.CapabilityHostSettings,
            RemoteMethods.CapabilityHostConfigSync,
        ],
        // Null TerminalBuild negotiates raw VT snapshots (SnapshotFormats.Vt) with zero libghostty-vt dependency.
        TerminalBuild = null,
    };

    public async Task<RemoteHostService> EnsureServiceAsync(CancellationToken cancellationToken = default)
    {
        if (_service is { } existing) return existing;
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_service is not null) return _service;
            var id = await identity.GetAsync().ConfigureAwait(false);
            _devices = new PairedPeerStore(Path.Combine(identity.Folder, "devices.json"));
            var service = new RemoteHostService(
                id,
                () => new DeviceDescription(DeviceName, DeviceKind.Desktop),
                _devices,
                workspace,
                BuildHello());

            var password = await GetOrCreateAccessPasswordLockedAsync().ConfigureAwait(false);
            service.SetAccessPassword(password);
            ApplyTrustAccountPolicyLocked(service);
            _service = service;
            return service;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task SetTrustAccountDevicesAsync(bool enabled, CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            _trustAccountDevices = enabled;
            if (_service is not null)
            {
                ApplyTrustAccountPolicyLocked(_service);
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task ApplyAsync(CancellationToken cancellationToken = default)
    {
        var service = await EnsureServiceAsync(cancellationToken).ConfigureAwait(false);

        // LAN listener
        if (settings.Current.Remote.LanEnabled)
        {
            try
            {
                service.StartLan(LanPort);
                _listenError = null;
            }
            catch (Exception ex) when (ex is SocketException or IOException or UnauthorizedAccessException)
            {
                _listenError = ex.Message;
            }
        }
        else
        {
            await service.StopLanAsync().ConfigureAwait(false);
            _listenError = null;
        }

        // Standing relay host link
        await relay.LoadAsync().ConfigureAwait(false);
        (string Url, string AccountId)? wanted = settings.Current.Remote.RelayHostEnabled
            && await relay.IsUsableAsync().ConfigureAwait(false)
            && relay.Account is { } account
            ? (relay.Url, account.Id)
            : null;
        if (_relayLink is { } existing && wanted != _relayLinkFor)
        {
            _relayLink = null;
            _relayLinkFor = null;
            await existing.DisposeAsync().ConfigureAwait(false);
        }
        if (wanted is not null)
        {
            EnsureMonitorsStarted();
            if (_relayLink is null)
            {
                var id = await identity.GetAsync().ConfigureAwait(false);
                _relayLink = new RelayHostLink(
                    (fresh, ct) => relay.GetAsync(fresh, ct),
                    id,
                    () => DeviceName,
                    transport => service.ServeAsync(transport))
                {
                    Features = () =>
                    {
                        var features = new List<string>(2) { RelayHostFeatures.ProtocolV2 };
                        if (_service?.AcceptsPassword == true) features.Add(RelayHostFeatures.PasswordAccess);
                        return features;
                    },
                };
                _relayLinkFor = wanted;
                _relayLink.Start();
            }
        }
    }

    private void EnsureMonitorsStarted()
    {
        if (Interlocked.Exchange(ref _monitorsStarted, 1) != 0) return;
        relay.Changed += OnRelayChanged;
        try
        {
            NetworkChange.NetworkAddressChanged += OnNetworkChanged;
            NetworkChange.NetworkAvailabilityChanged += OnNetworkAvailabilityChanged;
        }
        catch (Exception e) when (e is NetworkInformationException or PlatformNotSupportedException or NotSupportedException)
        {
        }
    }

    private void OnRelayChanged() => _ = Task.Run(() => ApplyAsync());

    private void OnNetworkChanged(object? sender, EventArgs e) => _relayLink?.NudgeReconnect();

    private void OnNetworkAvailabilityChanged(object? sender, NetworkAvailabilityEventArgs e)
    {
        if (e.IsAvailable) _relayLink?.NudgeReconnect();
    }

    public async Task<string> GetAccessPasswordAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await GetOrCreateAccessPasswordLockedAsync().ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<string> ResetAccessPasswordAsync(bool revokeExisting = true, CancellationToken cancellationToken = default)
    {
        var next = AccessPassword.Generate();
        return await SetAccessPasswordAsync(next, revokeExisting, cancellationToken).ConfigureAwait(false);
    }

    public async Task<string> SetAccessPasswordAsync(string rawPassword, bool revokeExisting = true, CancellationToken cancellationToken = default)
    {
        var normalized = AccessPassword.Normalize(rawPassword)
            ?? throw new ArgumentException($"Access password must be exactly {AccessPassword.Length} ASCII letters/digits.");

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            _accessPassword = normalized;
            await identity.SaveSecretAsync(CliIdentityProvider.AccessPasswordName, normalized).ConfigureAwait(false);
            if (_service is not null)
            {
                _service.SetAccessPassword(normalized);
                if (revokeExisting)
                {
                    await _service.RevokePasswordDevicesAsync().ConfigureAwait(false);
                }
            }
            return normalized;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<string> OpenPairingLinkAsync(TimeSpan duration, CancellationToken cancellationToken = default)
    {
        var service = await EnsureServiceAsync(cancellationToken).ConfigureAwait(false);
        if (!settings.Current.Remote.LanEnabled)
        {
            settings.Update(s => s.Remote.LanEnabled = true);
            settings.Flush();
            await ApplyAsync(cancellationToken).ConfigureAwait(false);
        }

        _ = service.OpenPairing(duration);
        var addresses = CollectLanAddresses(LanPort);
        var link = service.CreatePairingLink(addresses);
        return link?.ToString() ?? throw new InvalidOperationException("Could not create pairing link.");
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _monitorsStarted, 0) == 1)
        {
            relay.Changed -= OnRelayChanged;
            try
            {
                NetworkChange.NetworkAddressChanged -= OnNetworkChanged;
                NetworkChange.NetworkAvailabilityChanged -= OnNetworkAvailabilityChanged;
            }
            catch (Exception e) when (e is NetworkInformationException or PlatformNotSupportedException or NotSupportedException)
            {
            }
        }
        if (_relayLink is not null)
        {
            await _relayLink.DisposeAsync().ConfigureAwait(false);
            _relayLink = null;
            _relayLinkFor = null;
        }
        if (_service is not null)
        {
            await _service.DisposeAsync().ConfigureAwait(false);
            _service = null;
        }
        await workspace.DisposeAsync().ConfigureAwait(false);
    }

    private void ApplyTrustAccountPolicyLocked(RemoteHostService service)
    {
        if (!_trustAccountDevices)
        {
            service.AutoTrustPeer = null;
            return;
        }

        service.AutoTrustPeer = async (publicKey, _, ct) =>
        {
            var endpoint = await relay.GetAsync(cancellationToken: ct).ConfigureAwait(false);
            if (endpoint is null)
            {
                return false;
            }
            var devices = await RelayAccountClient.ListDevicesAsync(endpoint, ct).ConfigureAwait(false);
            return devices.Any(d => string.Equals(d.Id, publicKey.DeviceId, StringComparison.Ordinal));
        };
    }

    private async Task<string> GetOrCreateAccessPasswordLockedAsync()
    {
        if (!string.IsNullOrEmpty(_accessPassword)) return _accessPassword;
        var stored = AccessPassword.Normalize(await identity.LoadSecretAsync(CliIdentityProvider.AccessPasswordName).ConfigureAwait(false));
        if (stored is not null)
        {
            _accessPassword = stored;
            return stored;
        }

        var generated = AccessPassword.Generate();
        _accessPassword = generated;
        await identity.SaveSecretAsync(CliIdentityProvider.AccessPasswordName, generated).ConfigureAwait(false);
        return generated;
    }

    private static IEnumerable<string> CollectLanAddresses(int port)
    {
        var results = new List<string>();
        try
        {
            foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (ni.OperationalStatus != OperationalStatus.Up || ni.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
                foreach (var addr in ni.GetIPProperties().UnicastAddresses)
                {
                    if (addr.Address.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(addr.Address))
                    {
                        results.Add($"{addr.Address}:{port}");
                    }
                }
            }
        }
        catch
        {
        }

        if (results.Count == 0) results.Add($"127.0.0.1:{port}");
        return results;
    }
}
