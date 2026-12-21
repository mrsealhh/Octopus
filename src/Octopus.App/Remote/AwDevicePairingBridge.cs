using AwA.Arc.QrCode;
using CommunityToolkit.Mvvm.ComponentModel;
using Octopus.App.Account;
using Octopus.App.Platform;
using Octopus.App.Sidebar;
using Octopus.Remote.Client;
using Octopus.Remote.Host;
using Octopus.Remote.Protocol;
using Octopus.Remote.Security;
using Octopus.Remote.Transport;

namespace Octopus.App.Remote;

/// <summary>Result of pairing a client device with a host over an E2E encrypted <see cref="SecureChannel"/>.</summary>
public sealed record AwPairingHandshakeResult(
    PairedPeer Peer,
    RemoteHostClient Client,
    bool WasPaired,
    string? ObservedSas = null);

/// <summary>
/// Live QR pairing &amp; access-password bridge built on <see cref="AwRemoteHostBridge"/>,
/// <see cref="PairingLink"/>, <see cref="AccessPassword"/>, and <see cref="RemoteHostService"/>.
/// Drives <see cref="AwAccountQrPairingView"/> and <see cref="AwDeviceSwitcherView"/> without ever logging
/// or leaking private keys, access passwords, or one-time pairing tokens.
/// </summary>
public sealed partial class AwDevicePairingBridge : ObservableObject, IDisposable
{
    public static readonly TimeSpan DefaultPairingDuration = TimeSpan.FromMinutes(5);

    private readonly AwRemoteHostBridge _hostBridge;
    private readonly AwUiDispatcher? _dispatcher;
    private IReadOnlyList<string> _lastAddresses = [];
    private bool _disposed;

    public AwDevicePairingBridge(AwRemoteHostBridge hostBridge, AwUiDispatcher? dispatcher = null)
    {
        _hostBridge = hostBridge ?? throw new ArgumentNullException(nameof(hostBridge));
        _dispatcher = dispatcher;
        _hostBridge.Changed += OnHostBridgeChanged;
        SyncPairingState();
    }

    public AwRemoteHostBridge HostBridge => _hostBridge;

    [ObservableProperty]
    public partial PairingLink? CurrentPairingLink { get; private set; }

    [ObservableProperty]
    public partial string PairingUri { get; private set; } = string.Empty;

    [ObservableProperty]
    public partial string FormattedAccessPassword { get; private set; } = string.Empty;

    [ObservableProperty]
    public partial QrCodeStatus QrStatus { get; private set; } = QrCodeStatus.Expired;

    [ObservableProperty]
    public partial DateTimeOffset? ExpiresAt { get; private set; }

    [ObservableProperty]
    public partial IReadOnlyList<PairingRequest> PendingRequests { get; private set; } = [];

    public event EventHandler? Changed;

    /// <summary>
    /// Opens a fresh pairing window on <see cref="RemoteHostService"/>, generates a cryptographically signed
    /// <see cref="PairingLink"/> (<c>octopus://pair?v=1&amp;id=...&amp;fp=...&amp;t=...&amp;n=...&amp;a=...</c>),
    /// and ensures the 8-character host access password is ready.
    /// </summary>
    public async Task<PairingLink> OpenPairingSessionAsync(
        TimeSpan? duration = null,
        IReadOnlyList<string>? overrideAddresses = null,
        CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        var service = await _hostBridge.GetOrStartHostServiceAsync(cancellationToken).ConfigureAwait(false);
        var formattedPassword = await _hostBridge.GetFormattedAccessPasswordAsync(cancellationToken).ConfigureAwait(false);

        var window = service.OpenPairing(duration ?? DefaultPairingDuration);
        var addresses = overrideAddresses is { Count: > 0 }
            ? overrideAddresses
            : _hostBridge.CollectReachableAddresses();
        _lastAddresses = addresses;

        var link = service.CreatePairingLink(addresses)
            ?? throw new InvalidOperationException("Failed to create a pairing link while the pairing window is open.");

        await DispatchAsync(() =>
        {
            FormattedAccessPassword = formattedPassword;
            CurrentPairingLink = link;
            PairingUri = link.ToString();
            ExpiresAt = window.ExpiresAt;
            QrStatus = QrCodeStatus.Active;
            PendingRequests = service.PairingRequests;
            Changed?.Invoke(this, EventArgs.Empty);
        }, cancellationToken).ConfigureAwait(false);

        return link;
    }

    /// <summary>
    /// Rotates the one-time pairing token inside the active window (or opens a new window if expired) and rebuilds
    /// the QR pairing URI.
    /// </summary>
    public async Task<PairingLink> RefreshPairingSessionAsync(
        IReadOnlyList<string>? overrideAddresses = null,
        CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        var service = await _hostBridge.GetOrStartHostServiceAsync(cancellationToken).ConfigureAwait(false);
        if (!service.RefreshPairingToken())
        {
            return await OpenPairingSessionAsync(overrideAddresses: overrideAddresses, cancellationToken: cancellationToken).ConfigureAwait(false);
        }

        var addresses = overrideAddresses is { Count: > 0 }
            ? overrideAddresses
            : _lastAddresses.Count > 0 ? _lastAddresses : _hostBridge.CollectReachableAddresses();
        _lastAddresses = addresses;

        var link = service.CreatePairingLink(addresses)
            ?? throw new InvalidOperationException("Pairing window expired while refreshing the pairing link.");

        await DispatchAsync(() =>
        {
            CurrentPairingLink = link;
            PairingUri = link.ToString();
            ExpiresAt = service.Pairing?.ExpiresAt;
            QrStatus = QrCodeStatus.Active;
            PendingRequests = service.PairingRequests;
            Changed?.Invoke(this, EventArgs.Empty);
        }, cancellationToken).ConfigureAwait(false);

        return link;
    }

    /// <summary>Rotates the 8-character host access password via <see cref="AccessPassword.Generate"/>.</summary>
    public async Task<string> RegenerateAccessPasswordAsync(
        bool revokePasswordDevices = false,
        CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        var formatted = await _hostBridge.RegenerateAccessPasswordAsync(revokePasswordDevices, cancellationToken).ConfigureAwait(false);
        await DispatchAsync(() =>
        {
            FormattedAccessPassword = formatted;
            Changed?.Invoke(this, EventArgs.Empty);
        }, cancellationToken).ConfigureAwait(false);
        return formatted;
    }

    /// <summary>Closes the active pairing window and marks the QR pairing state as expired.</summary>
    public void ClosePairingSession()
    {
        if (_disposed)
        {
            return;
        }

        _hostBridge.HostService?.ClosePairing();
        Dispatch(() =>
        {
            CurrentPairingLink = null;
            PairingUri = string.Empty;
            ExpiresAt = null;
            QrStatus = QrCodeStatus.Expired;
            PendingRequests = [];
            Changed?.Invoke(this, EventArgs.Empty);
        });
    }

    /// <summary>Approves a pending SAS pairing request by peer device id.</summary>
    public bool AllowRequest(string deviceId)
    {
        var req = FindPendingRequest(deviceId);
        if (req is null)
        {
            return false;
        }

        req.Allow();
        SyncPairingState();
        return true;
    }

    /// <summary>Refuses a pending SAS pairing request by peer device id.</summary>
    public bool RefuseRequest(string deviceId)
    {
        var req = FindPendingRequest(deviceId);
        if (req is null)
        {
            return false;
        }

        req.Refuse();
        SyncPairingState();
        return true;
    }

    /// <summary>Parses a scanned or pasted <c>octopus://pair?...</c> URI using <see cref="PairingLink.TryParse"/>.</summary>
    public static bool TryParsePairingUri(string? uriText, out PairingLink? link)
    {
        link = PairingLink.TryParse(uriText);
        return link is not null;
    }

    /// <summary>
    /// Pairs a client device with a host described by <paramref name="pairingUri"/> over a real E2E encrypted
    /// <see cref="SecureChannel"/> (verifying the host's SHA-256 public key fingerprint and one-time pairing token),
    /// persists the host into <paramref name="clientHostStore"/>, and returns the connected client.
    /// </summary>
    public static async Task<AwPairingHandshakeResult> PairWithUriAsync(
        string pairingUri,
        DeviceIdentity clientIdentity,
        DeviceDescription clientDescription,
        Func<Uri, CancellationToken, Task<IMessageTransport>> dialTransport,
        PairedPeerStore? clientHostStore = null,
        HelloMessage? clientHello = null,
        Action<string>? onPendingSas = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(clientIdentity);
        ArgumentNullException.ThrowIfNull(clientDescription);
        ArgumentNullException.ThrowIfNull(dialTransport);

        var link = PairingLink.TryParse(pairingUri)
            ?? throw new FormatException("Invalid Octopus pairing URI.");

        var addressText = link.Addresses.FirstOrDefault()
            ?? $"octopus-relay://{link.DeviceId}";
        if (!Uri.TryCreate(addressText, UriKind.Absolute, out var address))
        {
            throw new FormatException("Pairing URI does not contain a valid host address.");
        }

        string? observedSas = null;
        var transport = await dialTransport(address, cancellationToken).ConfigureAwait(false);
        var expected = PeerExpectation.WithFingerprint(link.Fingerprint);
        var options = new ConnectOptions
        {
            RequestPairing = true,
            Token = link.Token,
            OnPending = sas =>
            {
                observedSas = sas;
                onPendingSas?.Invoke(sas);
            },
        };

        var client = await AwRemoteHostBridge.ConnectEncryptedClientAsync(
            transport,
            clientIdentity,
            clientDescription,
            expected,
            clientHello,
            options,
            cancellationToken).ConfigureAwait(false);

        var addressesToStore = string.Equals(address.Scheme, RemoteHostConnections.RelayScheme, StringComparison.OrdinalIgnoreCase)
            ? Array.Empty<string>()
            : [address.ToString()];
        var peer = clientHostStore is not null
            ? clientHostStore.Add(client.Host, client.HostDescription, addressesToStore)
            : new PairedPeer
            {
                Id = client.Host.DeviceId,
                Name = client.HostDescription.Name,
                Kind = client.HostDescription.Kind,
                PublicKey = Convert.ToBase64String(client.Host.Bytes),
                PairedAt = DateTimeOffset.UtcNow,
                LastSeenAt = DateTimeOffset.UtcNow,
                Addresses = [.. addressesToStore],
            };

        return new AwPairingHandshakeResult(peer, client, client.WasPaired, observedSas);
    }

    /// <summary>
    /// Pairs a client device with a host using its 8-character <see cref="AccessPassword"/> over an E2E encrypted
    /// <see cref="SecureChannel"/> without ever transmitting the password on the wire.
    /// </summary>
    public static async Task<AwPairingHandshakeResult> ConnectWithPasswordAsync(
        string hostDeviceId,
        string accessPassword,
        DeviceIdentity clientIdentity,
        DeviceDescription clientDescription,
        IMessageTransport transport,
        PairedPeerStore? clientHostStore = null,
        HelloMessage? clientHello = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(hostDeviceId);
        ArgumentNullException.ThrowIfNull(clientIdentity);
        ArgumentNullException.ThrowIfNull(clientDescription);
        ArgumentNullException.ThrowIfNull(transport);

        var normalized = AccessPassword.Normalize(accessPassword)
            ?? throw new ArgumentException("An access password must be 8 ASCII letters or digits.", nameof(accessPassword));

        var expected = PeerExpectation.WithDeviceId(hostDeviceId);
        var options = new ConnectOptions { Password = normalized };
        var client = await AwRemoteHostBridge.ConnectEncryptedClientAsync(
            transport,
            clientIdentity,
            clientDescription,
            expected,
            clientHello,
            options,
            cancellationToken).ConfigureAwait(false);

        var peer = clientHostStore is not null
            ? clientHostStore.Add(client.Host, client.HostDescription, via: PairedVia.Password)
            : new PairedPeer
            {
                Id = client.Host.DeviceId,
                Name = client.HostDescription.Name,
                Kind = client.HostDescription.Kind,
                PublicKey = Convert.ToBase64String(client.Host.Bytes),
                PairedAt = DateTimeOffset.UtcNow,
                LastSeenAt = DateTimeOffset.UtcNow,
                Via = PairedVia.Password,
            };

        return new AwPairingHandshakeResult(peer, client, client.WasPaired);
    }

    /// <summary>Creates an <see cref="AwAccountQrPairingView"/> seeded with this host's live pairing URI.</summary>
    public AwAccountQrPairingView CreateQrPairingView() => new()
    {
        HostName = _hostBridge.DeviceName,
        InitialPairingUri = PairingUri,
    };

    /// <summary>Synchronizes paired/connected devices into <paramref name="sidebarState"/> for <see cref="AwDeviceSwitcherView"/>.</summary>
    public void SyncDeviceSwitcher(AwSidebarState sidebarState, int localProjectCount = 0) =>
        _hostBridge.SyncToSidebar(sidebarState, localProjectCount);

    /// <summary>Creates a live <see cref="AwDeviceSwitcherView"/> bound to <see cref="HostBridge"/>.</summary>
    public AwDeviceSwitcherView CreateDeviceSwitcherView(
        AwSidebarState? sidebarState = null,
        Action? onManageRemoteHosts = null,
        Action? onManageSshHosts = null) =>
        _hostBridge.CreateDeviceSwitcherView(sidebarState, onManageRemoteHosts, onManageSshHosts);

    /// <summary>Returns a secret-free diagnostic summary (never includes passwords or one-time tokens).</summary>
    public override string ToString() =>
        $"AwDevicePairingBridge(Device={_hostBridge.DeviceName}, Status={QrStatus}, Pending={PendingRequests.Count})";

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _hostBridge.Changed -= OnHostBridgeChanged;
    }

    private PairingRequest? FindPendingRequest(string deviceId)
    {
        var service = _hostBridge.HostService;
        return service?.PairingRequests.FirstOrDefault(r => string.Equals(r.DeviceId, deviceId, StringComparison.Ordinal));
    }

    private void OnHostBridgeChanged(object? sender, EventArgs e) => SyncPairingState();

    private void SyncPairingState()
    {
        if (_disposed)
        {
            return;
        }

        Dispatch(() =>
        {
            var service = _hostBridge.HostService;
            var window = service?.Pairing;
            if (window is { IsOpen: true })
            {
                ExpiresAt = window.ExpiresAt;
                QrStatus = window.Token is not null ? QrCodeStatus.Active : QrCodeStatus.Expired;
                PendingRequests = service?.PairingRequests ?? [];
            }
            else
            {
                ExpiresAt = null;
                QrStatus = QrCodeStatus.Expired;
                PendingRequests = [];
            }

            Changed?.Invoke(this, EventArgs.Empty);
        });
    }

    private Task DispatchAsync(Action action, CancellationToken cancellationToken)
    {
        if (_disposed)
        {
            return Task.CompletedTask;
        }

        if (_dispatcher is not null && !_dispatcher.CheckAccess())
        {
            return _dispatcher.InvokeAsync(() =>
            {
                if (!_disposed)
                {
                    action();
                }
            }, cancellationToken);
        }

        action();
        return Task.CompletedTask;
    }

    private void Dispatch(Action action)
    {
        if (_disposed)
        {
            return;
        }

        if (_dispatcher is not null && !_dispatcher.CheckAccess())
        {
            _dispatcher.Post(() =>
            {
                if (!_disposed)
                {
                    action();
                }
            });
            return;
        }

        action();
    }

    private void ThrowIfDisposed() => ObjectDisposedException.ThrowIf(_disposed, this);
}
