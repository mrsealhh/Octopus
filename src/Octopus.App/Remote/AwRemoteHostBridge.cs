using System.Net;
using CommunityToolkit.Mvvm.ComponentModel;
using Octopus.App.Platform;
using Octopus.App.Sidebar;
using Octopus.Remote.Client;
using Octopus.Remote.Host;
using Octopus.Remote.Protocol;
using Octopus.Remote.Security;
using Octopus.Remote.Transport;
using Octopus.Storage;

namespace Octopus.App.Remote;

/// <summary>Public-only summary of this device's ECDSA P-256 identity (never contains private key material).</summary>
public sealed record AwLocalDeviceIdentityInfo(
    string DeviceId,
    string FingerprintHex,
    string DeviceName,
    DeviceKind Kind);

/// <summary>Public-only summary of a paired remote device or host displayed in pairing and switcher UIs.</summary>
public sealed record AwPairedDeviceSummary(
    string DeviceId,
    string Name,
    DeviceKind Kind,
    bool IsOnline,
    bool IsConnecting,
    bool IsHostConnection,
    string? Via,
    DateTimeOffset PairedAt,
    DateTimeOffset? LastSeenAt);

/// <summary>
/// Live bridge over <see cref="RemoteHostRuntime"/>, <see cref="RemoteHostService"/>, <see cref="RemoteClientRuntime"/>,
/// and <see cref="RemoteIdentityProvider"/> providing ECDSA P-256 identity management, E2E encrypted
/// <see cref="SecureChannel"/> (ECDH + HKDF-SHA256 + AES-256-GCM) host/client connections, 8-character
/// <see cref="AccessPassword"/> rotation, and live <see cref="AwDeviceSwitcherView"/> synchronization.
/// Never logs or exposes private keys, access passwords, or pairing tokens.
/// </summary>
public sealed partial class AwRemoteHostBridge : ObservableObject, IDisposable
{
    private readonly Lazy<RemoteHostRuntime>? _hostRuntimeLazy;
    private readonly RemoteClientRuntime? _clientRuntime;
    private readonly RemoteIdentityProvider? _identityProvider;
    private readonly ISettingsStore? _settings;
    private readonly AwSidebarState? _sidebarState;
    private readonly AwUiDispatcher? _dispatcher;
    private readonly Lock _gate = new();
    private readonly bool _subscribedSettings;
    private volatile RemoteHostRuntime? _hostRuntime;
    private RemoteHostService? _service;
    private DeviceIdentity? _ownedIdentity;
    private string? _directAccessPassword;
    private readonly bool _ownsService;
    private bool _disposed;

    /// <summary>Creates a production bridge backed by <see cref="RemoteHostRuntime"/> and optional <see cref="RemoteClientRuntime"/>.</summary>
    public AwRemoteHostBridge(
        RemoteHostRuntime hostRuntime,
        RemoteIdentityProvider identityProvider,
        ISettingsStore settings,
        RemoteClientRuntime? clientRuntime = null,
        AwSidebarState? sidebarState = null,
        AwUiDispatcher? dispatcher = null)
    {
        _hostRuntime = hostRuntime ?? throw new ArgumentNullException(nameof(hostRuntime));
        _identityProvider = identityProvider ?? throw new ArgumentNullException(nameof(identityProvider));
        _settings = settings ?? throw new ArgumentNullException(nameof(settings));
        _clientRuntime = clientRuntime;
        _sidebarState = sidebarState;
        _dispatcher = dispatcher;

        DeviceName = _hostRuntime.DeviceName;
        _hostRuntime.Changed += OnHostRuntimeChanged;
        if (_clientRuntime is not null)
        {
            _clientRuntime.StateChanged += OnClientStateChanged;
            _clientRuntime.Hosts.Changed += OnClientHostsChanged;
        }

        if (_hostRuntime.Service is { } existing)
        {
            AttachService(existing);
        }

        SyncSnapshots();
    }

    /// <summary>
    /// Creates a production bridge that resolves <see cref="RemoteHostRuntime"/> lazily on demand so cold startup
    /// skips instantiating <c>HeadlessHostWorkspace</c> whenever LAN and Relay hosting are both disabled.
    /// </summary>
    public AwRemoteHostBridge(
        Lazy<RemoteHostRuntime> hostRuntimeFactory,
        RemoteIdentityProvider identityProvider,
        ISettingsStore settings,
        RemoteClientRuntime? clientRuntime = null,
        AwSidebarState? sidebarState = null,
        AwUiDispatcher? dispatcher = null)
    {
        _hostRuntimeLazy = hostRuntimeFactory ?? throw new ArgumentNullException(nameof(hostRuntimeFactory));
        _identityProvider = identityProvider ?? throw new ArgumentNullException(nameof(identityProvider));
        _settings = settings ?? throw new ArgumentNullException(nameof(settings));
        _clientRuntime = clientRuntime;
        _sidebarState = sidebarState;
        _dispatcher = dispatcher;

        _settings.Changed += OnSettingsChanged;
        _subscribedSettings = true;

        if (_clientRuntime is not null)
        {
            _clientRuntime.StateChanged += OnClientStateChanged;
            _clientRuntime.Hosts.Changed += OnClientHostsChanged;
        }

        if (ShouldActivateHostRuntime())
        {
            _ = EnsureHostRuntime();
        }

        DeviceName = ResolveDeviceName();
        SyncSnapshots();
    }

    /// <summary>
    /// Creates a bridge directly around a <see cref="RemoteHostService"/> (useful for isolated headless hosts and tests
    /// without requiring relay infrastructure).
    /// </summary>
    public AwRemoteHostBridge(
        RemoteHostService hostService,
        string deviceName,
        RemoteClientRuntime? clientRuntime = null,
        AwSidebarState? sidebarState = null,
        AwUiDispatcher? dispatcher = null,
        bool ownsService = false)
    {
        ArgumentNullException.ThrowIfNull(hostService);
        _service = hostService;
        _ownsService = ownsService;
        _clientRuntime = clientRuntime;
        _sidebarState = sidebarState;
        _dispatcher = dispatcher;
        DeviceName = string.IsNullOrWhiteSpace(deviceName) ? Environment.MachineName : deviceName.Trim();

        AttachService(hostService);
        if (_clientRuntime is not null)
        {
            _clientRuntime.StateChanged += OnClientStateChanged;
            _clientRuntime.Hosts.Changed += OnClientHostsChanged;
        }

        SyncSnapshots();
    }

    /// <summary>True once the underlying <see cref="RemoteHostRuntime"/> has been materialized.</summary>
    public bool IsHostRuntimeInitialized => _hostRuntime is not null;

    public RemoteHostRuntime? HostRuntime
    {
        get
        {
            if (_hostRuntime is { } existing)
            {
                return existing;
            }

            return _hostRuntimeLazy is not null && ShouldActivateHostRuntime()
                ? EnsureHostRuntime()
                : null;
        }
    }

    public RemoteClientRuntime? ClientRuntime => _clientRuntime;

    public RemoteHostService? HostService
    {
        get
        {
            lock (_gate)
            {
                return _service ?? _hostRuntime?.Service;
            }
        }
    }

    [ObservableProperty]
    public partial string LocalDeviceId { get; private set; } = string.Empty;

    [ObservableProperty]
    public partial string LocalFingerprintHex { get; private set; } = string.Empty;

    [ObservableProperty]
    public partial string DeviceName { get; private set; } = Environment.MachineName;

    [ObservableProperty]
    public partial bool IsHostingLan { get; private set; }

    [ObservableProperty]
    public partial int? LanPort { get; private set; }

    [ObservableProperty]
    public partial bool AcceptsPassword { get; private set; }

    [ObservableProperty]
    public partial bool PasswordAccessSuspended { get; private set; }

    [ObservableProperty]
    public partial IReadOnlyList<ConnectedDevice> ConnectedDevices { get; private set; } = [];

    [ObservableProperty]
    public partial IReadOnlyList<AwPairedDeviceSummary> PairedDevices { get; private set; } = [];

    [ObservableProperty]
    public partial IReadOnlyList<AwDeviceEntry> DeviceEntries { get; private set; } = [];

    public event EventHandler? Changed;

    /// <summary>Loads or creates this device's ECDSA P-256 identity and returns public-only metadata.</summary>
    public async Task<AwLocalDeviceIdentityInfo> EnsureIdentityAsync(CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        cancellationToken.ThrowIfCancellationRequested();

        DeviceIdentity identity;
        if (HostService is { } svc)
        {
            identity = svc.Identity;
        }
        else if (_identityProvider is not null)
        {
            identity = await _identityProvider.GetAsync().ConfigureAwait(false);
        }
        else
        {
            lock (_gate)
            {
                _ownedIdentity ??= DeviceIdentity.Create();
                identity = _ownedIdentity;
            }
        }

        var fingerprint = Convert.ToHexString(identity.PublicKey.Fingerprint());
        var info = new AwLocalDeviceIdentityInfo(identity.Id, fingerprint, ResolveDeviceName(), DeviceKind.Desktop);

        await DispatchAsync(() =>
        {
            LocalDeviceId = info.DeviceId;
            LocalFingerprintHex = info.FingerprintHex;
            DeviceName = info.DeviceName;
            SyncSnapshots();
        }, cancellationToken).ConfigureAwait(false);

        return info;
    }

    /// <summary>Ensures the underlying <see cref="RemoteHostService"/> is initialized and subscribed.</summary>
    public async Task<RemoteHostService> GetOrStartHostServiceAsync(CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        cancellationToken.ThrowIfCancellationRequested();

        if (HostService is { } ready)
        {
            AttachService(ready);
            SyncSnapshots();
            return ready;
        }

        var hostRuntime = EnsureHostRuntime()
            ?? throw new InvalidOperationException("No RemoteHostRuntime or RemoteHostService is configured for this bridge.");

        var service = await hostRuntime.GetAsync().ConfigureAwait(false);
        AttachService(service);
        await DispatchAsync(SyncSnapshots, cancellationToken).ConfigureAwait(false);
        return service;
    }

    /// <summary>Starts the local network WebSocket host listener on <paramref name="port"/> (0 picks an ephemeral port).</summary>
    public async Task<int> StartLanAsync(int port = 0, IPAddress? address = null, CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        var service = await GetOrStartHostServiceAsync(cancellationToken).ConfigureAwait(false);
        service.StartLan(port, address);
        await DispatchAsync(SyncSnapshots, cancellationToken).ConfigureAwait(false);
        return service.LanPort ?? port;
    }

    /// <summary>Stops the local network WebSocket host listener.</summary>
    public async Task StopLanAsync(CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        cancellationToken.ThrowIfCancellationRequested();
        if (HostService is { } service)
        {
            await service.StopLanAsync().ConfigureAwait(false);
        }

        await DispatchAsync(SyncSnapshots, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Returns reachable LAN + relay addresses for pairing links.</summary>
    public IReadOnlyList<string> CollectReachableAddresses()
    {
        var addresses = new List<string>();
        var hostRuntime = _hostRuntime ?? (ShouldActivateHostRuntime() ? EnsureHostRuntime() : null);
        if (hostRuntime is not null)
        {
            addresses.AddRange(hostRuntime.LanAddresses());
            if (!string.IsNullOrWhiteSpace(hostRuntime.RelayAddress))
            {
                addresses.Add(hostRuntime.RelayAddress);
            }
        }
        else if (HostService is { LanPort: { } port })
        {
            addresses.Add($"ws://{IPAddress.Loopback}:{port}");
        }

        return addresses.Distinct(StringComparer.Ordinal).ToList();
    }

    /// <summary>
    /// Retrieves (or lazily generates) the normalized 8-character host access password without logging it.
    /// Returns the formatted display form (<c>XXXX-XXXX</c>) via <see cref="AccessPassword.Format"/>.
    /// </summary>
    public async Task<string> GetFormattedAccessPasswordAsync(CancellationToken cancellationToken = default)
    {
        var normalized = await GetNormalizedAccessPasswordAsync(cancellationToken).ConfigureAwait(false);
        return AccessPassword.Format(normalized);
    }

    /// <summary>
    /// Retrieves (or lazily generates) the normalized 8-character host access password without logging it.
    /// </summary>
    public async Task<string> GetNormalizedAccessPasswordAsync(CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        cancellationToken.ThrowIfCancellationRequested();

        if (EnsureHostRuntime() is { } hostRuntime)
        {
            return await hostRuntime.GetAccessPasswordAsync().ConfigureAwait(false);
        }

        var service = await GetOrStartHostServiceAsync(cancellationToken).ConfigureAwait(false);
        if (service.AccessPassword is { } existing)
        {
            return existing;
        }

        string created;
        lock (_gate)
        {
            _directAccessPassword ??= AccessPassword.Generate();
            created = _directAccessPassword;
        }

        service.SetAccessPassword(created);
        await DispatchAsync(SyncSnapshots, cancellationToken).ConfigureAwait(false);
        return created;
    }

    /// <summary>Rotates the host access password to a fresh CSPRNG 8-character code and returns its formatted form.</summary>
    public async Task<string> RegenerateAccessPasswordAsync(
        bool revokePasswordDevices = false,
        CancellationToken cancellationToken = default)
    {
        var normalized = await SetAccessPasswordCoreAsync(null, revokePasswordDevices, cancellationToken).ConfigureAwait(false);
        return AccessPassword.Format(normalized);
    }

    /// <summary>Sets a user-chosen 8-character access password (validated via <see cref="AccessPassword.Normalize"/>).</summary>
    public async Task<string> SetAccessPasswordAsync(
        string password,
        bool revokePasswordDevices = false,
        CancellationToken cancellationToken = default)
    {
        var normalized = AccessPassword.Normalize(password)
            ?? throw new ArgumentException("An access password must be 8 ASCII letters or digits.", nameof(password));
        var saved = await SetAccessPasswordCoreAsync(normalized, revokePasswordDevices, cancellationToken).ConfigureAwait(false);
        return AccessPassword.Format(saved);
    }

    /// <summary>Disables access-password entry on the host service.</summary>
    public async Task DisableAccessPasswordAsync(CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        cancellationToken.ThrowIfCancellationRequested();
        _settings?.Update(static s => s.Remote.PasswordAccessEnabled = false);

        if (HostService is { } service)
        {
            service.SetAccessPassword(null);
        }

        await DispatchAsync(SyncSnapshots, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Forgets a paired device on this host and immediately disconnects active sessions.</summary>
    public async Task RevokePeerAsync(string deviceId, CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentException.ThrowIfNullOrWhiteSpace(deviceId);

        if (HostService is { } service)
        {
            await service.RevokeAsync(deviceId).ConfigureAwait(false);
        }

        _clientRuntime?.Hosts.Remove(deviceId);
        await DispatchAsync(SyncSnapshots, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Establishes a real E2E encrypted <see cref="RemoteHostClient"/> connection over <paramref name="transport"/>
    /// (ECDSA P-256 identity authentication, ECDH P-256 + HKDF-SHA256 key derivation, AES-256-GCM transport frames).
    /// </summary>
    public static Task<RemoteHostClient> ConnectEncryptedClientAsync(
        IMessageTransport transport,
        DeviceIdentity clientIdentity,
        DeviceDescription clientDescription,
        PeerExpectation expectedHost,
        HelloMessage? clientHello = null,
        ConnectOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(transport);
        ArgumentNullException.ThrowIfNull(clientIdentity);
        ArgumentNullException.ThrowIfNull(clientDescription);
        ArgumentNullException.ThrowIfNull(expectedHost);

        var hello = clientHello ?? RemoteHostRuntime.Hello;
        return RemoteHostClient.ConnectAsync(
            transport,
            clientIdentity,
            clientDescription,
            expectedHost,
            hello,
            options,
            cancellationToken);
    }

    /// <summary>Builds live <see cref="AwDeviceEntry"/> items (Local host + paired remote/cloud hosts) for <see cref="AwDeviceSwitcherView"/>.</summary>
    public IReadOnlyList<AwDeviceEntry> BuildDeviceEntries(int localProjectCount = 0)
    {
        var entries = new List<AwDeviceEntry>();
        var localId = string.IsNullOrWhiteSpace(LocalDeviceId) ? "local" : "local";
        var localName = ResolveDeviceName();
        var localSubtitle = IsHostingLan && LanPort is { } port
            ? $"This machine · LAN :{port}"
            : "This machine";

        entries.Add(new AwDeviceEntry(
            Id: localId,
            Name: localName,
            Subtitle: localSubtitle,
            Kind: AwDeviceKind.Local,
            Status: AwDeviceConnectionStatus.Online,
            BackgroundHex: "#3B82F6",
            ProjectCount: localProjectCount));

        var seenIds = new HashSet<string>(StringComparer.Ordinal);
        if (_clientRuntime is not null)
        {
            foreach (var peer in _clientRuntime.Hosts.Peers)
            {
                seenIds.Add(peer.Id);
                var state = _clientRuntime.StateOf(peer.Id);
                var isCloud = peer.Kind == DeviceKind.Cloud || string.Equals(peer.Via, PairedVia.Account, StringComparison.Ordinal);
                entries.Add(new AwDeviceEntry(
                    Id: peer.Id,
                    Name: string.IsNullOrWhiteSpace(peer.Name) ? peer.Id : peer.Name,
                    Subtitle: BuildPeerSubtitle(peer, state),
                    Kind: isCloud ? AwDeviceKind.Cloud : AwDeviceKind.Remote,
                    Status: MapConnectionStatus(state),
                    BackgroundHex: isCloud ? "#0284C7" : "#6366F1"));
            }
        }

        if (HostService is { } service)
        {
            var connectedIds = service.Connections.Select(static c => c.DeviceId).ToHashSet(StringComparer.Ordinal);
            foreach (var peer in service.Devices.Peers)
            {
                if (!seenIds.Add(peer.Id))
                {
                    continue;
                }

                var online = connectedIds.Contains(peer.Id);
                var isCloud = peer.Kind == DeviceKind.Cloud || string.Equals(peer.Via, PairedVia.Account, StringComparison.Ordinal);
                entries.Add(new AwDeviceEntry(
                    Id: peer.Id,
                    Name: string.IsNullOrWhiteSpace(peer.Name) ? peer.Id : peer.Name,
                    Subtitle: online ? $"Connected · {peer.Kind}" : $"Paired · {peer.Kind}",
                    Kind: isCloud ? AwDeviceKind.Cloud : AwDeviceKind.Remote,
                    Status: online ? AwDeviceConnectionStatus.Online : AwDeviceConnectionStatus.Offline,
                    BackgroundHex: peer.Kind == DeviceKind.Phone ? "#10B981" : "#6366F1"));
            }
        }

        return entries;
    }

    /// <summary>Synchronizes the current local and paired devices into <paramref name="sidebarState"/>.</summary>
    public void SyncToSidebar(AwSidebarState sidebarState, int localProjectCount = 0)
    {
        ArgumentNullException.ThrowIfNull(sidebarState);
        var entries = BuildDeviceEntries(localProjectCount);
        sidebarState.SetDevices(entries);
    }

    /// <summary>Creates a live <see cref="AwDeviceSwitcherView"/> synchronized with this bridge's devices.</summary>
    public AwDeviceSwitcherView CreateDeviceSwitcherView(
        AwSidebarState? sidebarState = null,
        Action? onManageRemoteHosts = null,
        Action? onManageSshHosts = null)
    {
        var target = sidebarState ?? _sidebarState ?? new AwSidebarState();
        SyncToSidebar(target);
        return new AwDeviceSwitcherView
        {
            State = target,
            OnManageRemoteHosts = onManageRemoteHosts,
            OnManageSshHosts = onManageSshHosts,
        };
    }

    /// <summary>Returns a secret-free diagnostic summary (never includes private keys or access passwords).</summary>
    public override string ToString() =>
        $"AwRemoteHostBridge(Device={DeviceName}, Id={LocalDeviceId}, HostingLan={IsHostingLan}, Connected={ConnectedDevices.Count}, Paired={PairedDevices.Count})";

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        if (_subscribedSettings && _settings is not null)
        {
            _settings.Changed -= OnSettingsChanged;
        }

        _hostRuntime?.Changed -= OnHostRuntimeChanged;

        if (_clientRuntime is not null)
        {
            _clientRuntime.StateChanged -= OnClientStateChanged;
            _clientRuntime.Hosts.Changed -= OnClientHostsChanged;
        }

        RemoteHostService? serviceToDispose = null;
        lock (_gate)
        {
            if (_service is { } svc)
            {
                svc.Changed -= OnServiceChanged;
                svc.Devices.Changed -= OnServiceDevicesChanged;
                if (_ownsService)
                {
                    serviceToDispose = svc;
                }

                _service = null;
            }

            _ownedIdentity?.Dispose();
            _ownedIdentity = null;
        }

        if (serviceToDispose is not null)
        {
            _ = serviceToDispose.DisposeAsync().AsTask();
        }
    }

    private async Task<string> SetAccessPasswordCoreAsync(
        string? normalizedOrNullForRandom,
        bool revokePasswordDevices,
        CancellationToken cancellationToken)
    {
        ThrowIfDisposed();
        cancellationToken.ThrowIfCancellationRequested();

        if (EnsureHostRuntime() is { } hostRuntime)
        {
            if (_settings is not null && !_settings.Current.Remote.PasswordAccessEnabled)
            {
                _settings.Update(static s => s.Remote.PasswordAccessEnabled = true);
            }

            var updated = await hostRuntime.ChangeAccessPasswordAsync(normalizedOrNullForRandom, revokePasswordDevices).ConfigureAwait(false);
            await DispatchAsync(SyncSnapshots, cancellationToken).ConfigureAwait(false);
            return updated;
        }

        var service = await GetOrStartHostServiceAsync(cancellationToken).ConfigureAwait(false);
        var password = normalizedOrNullForRandom ?? AccessPassword.Generate();
        lock (_gate)
        {
            _directAccessPassword = password;
        }

        service.SetAccessPassword(password);
        if (revokePasswordDevices)
        {
            await service.RevokePasswordDevicesAsync().ConfigureAwait(false);
        }

        await DispatchAsync(SyncSnapshots, cancellationToken).ConfigureAwait(false);
        return password;
    }

    private void AttachService(RemoteHostService service)
    {
        lock (_gate)
        {
            if (ReferenceEquals(_service, service))
            {
                return;
            }

            if (_service is { } previous)
            {
                previous.Changed -= OnServiceChanged;
                previous.Devices.Changed -= OnServiceDevicesChanged;
            }

            _service = service;
            _service.Changed += OnServiceChanged;
            _service.Devices.Changed += OnServiceDevicesChanged;
        }
    }

    private bool ShouldActivateHostRuntime() =>
        _settings is { Current.Remote: { } remote } && (remote.LanEnabled || remote.RelayHostEnabled);

    private RemoteHostRuntime? EnsureHostRuntime()
    {
        if (_hostRuntime is { } existing)
        {
            return existing;
        }

        var lazy = _hostRuntimeLazy;
        if (lazy is null || _disposed)
        {
            return null;
        }

        var resolved = lazy.Value;
        var subscribed = false;
        lock (_gate)
        {
            if (_disposed)
            {
                return null;
            }

            if (_hostRuntime is null)
            {
                _hostRuntime = resolved;
                _hostRuntime.Changed += OnHostRuntimeChanged;
                subscribed = true;
            }
            else
            {
                resolved = _hostRuntime;
            }
        }

        if (subscribed && resolved.Service is { } svc)
        {
            AttachService(svc);
        }

        return resolved;
    }

    private void OnSettingsChanged(object? sender, EventArgs e)
    {
        if (_disposed)
        {
            return;
        }

        if (_hostRuntime is null && _hostRuntimeLazy is not null && ShouldActivateHostRuntime())
        {
            _ = EnsureHostRuntime();
            Dispatch(SyncSnapshots);
        }
    }

    private void OnHostRuntimeChanged()
    {
        if (_hostRuntime?.Service is { } service)
        {
            AttachService(service);
        }

        Dispatch(SyncSnapshots);
    }

    private void OnServiceChanged() => Dispatch(SyncSnapshots);

    private void OnServiceDevicesChanged() => Dispatch(SyncSnapshots);

    private void OnClientStateChanged(string _) => Dispatch(SyncSnapshots);

    private void OnClientHostsChanged() => Dispatch(SyncSnapshots);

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

    private void SyncSnapshots()
    {
        if (_disposed)
        {
            return;
        }

        var service = HostService;
        if (service is not null)
        {
            LocalDeviceId = service.Identity.Id;
            LocalFingerprintHex = Convert.ToHexString(service.Identity.PublicKey.Fingerprint());
            LanPort = service.LanPort;
            IsHostingLan = service.LanPort.HasValue;
            AcceptsPassword = service.AcceptsPassword;
            PasswordAccessSuspended = service.PasswordAccessSuspended;
            ConnectedDevices = service.Connections;
        }
        else
        {
            var hostRuntime = _hostRuntime;
            LanPort = null;
            IsHostingLan = false;
            AcceptsPassword = hostRuntime?.AcceptsPassword ?? (_settings?.Current.Remote.PasswordAccessEnabled == true);
            PasswordAccessSuspended = hostRuntime?.PasswordAccessSuspended == true;
            ConnectedDevices = [];
        }

        DeviceName = ResolveDeviceName();
        PairedDevices = BuildPairedSummaries(service);
        DeviceEntries = BuildDeviceEntries();

        _sidebarState?.SetDevices(DeviceEntries);

        Changed?.Invoke(this, EventArgs.Empty);
    }

    private List<AwPairedDeviceSummary> BuildPairedSummaries(RemoteHostService? service)
    {
        var list = new List<AwPairedDeviceSummary>();
        var seen = new HashSet<string>(StringComparer.Ordinal);

        if (_clientRuntime is not null)
        {
            foreach (var peer in _clientRuntime.Hosts.Peers)
            {
                seen.Add(peer.Id);
                var state = _clientRuntime.StateOf(peer.Id);
                list.Add(new AwPairedDeviceSummary(
                    peer.Id,
                    string.IsNullOrWhiteSpace(peer.Name) ? peer.Id : peer.Name,
                    peer.Kind,
                    IsOnline: state == RemoteHostState.Connected,
                    IsConnecting: state == RemoteHostState.Connecting,
                    IsHostConnection: true,
                    peer.Via,
                    peer.PairedAt,
                    peer.LastSeenAt));
            }
        }

        if (service is not null)
        {
            var connected = service.Connections.Select(static c => c.DeviceId).ToHashSet(StringComparer.Ordinal);
            foreach (var peer in service.Devices.Peers)
            {
                if (!seen.Add(peer.Id))
                {
                    continue;
                }

                list.Add(new AwPairedDeviceSummary(
                    peer.Id,
                    string.IsNullOrWhiteSpace(peer.Name) ? peer.Id : peer.Name,
                    peer.Kind,
                    IsOnline: connected.Contains(peer.Id),
                    IsConnecting: false,
                    IsHostConnection: false,
                    peer.Via,
                    peer.PairedAt,
                    peer.LastSeenAt));
            }
        }

        return list;
    }

    private string ResolveDeviceName()
    {
        if (_hostRuntime is not null)
        {
            return _hostRuntime.DeviceName;
        }

        if (_settings is not null && !string.IsNullOrWhiteSpace(_settings.Current.Remote.DeviceName))
        {
            return _settings.Current.Remote.DeviceName!.Trim();
        }

        return string.IsNullOrWhiteSpace(DeviceName) ? Environment.MachineName : DeviceName;
    }

    private static AwDeviceConnectionStatus MapConnectionStatus(RemoteHostState state) => state switch
    {
        RemoteHostState.Connected => AwDeviceConnectionStatus.Online,
        RemoteHostState.Connecting => AwDeviceConnectionStatus.Connecting,
        _ => AwDeviceConnectionStatus.Offline,
    };

    private static string BuildPeerSubtitle(PairedPeer peer, RemoteHostState state)
    {
        var stateLabel = state switch
        {
            RemoteHostState.Connected => "Online",
            RemoteHostState.Connecting => "Connecting",
            _ => "Offline",
        };
        return peer.Kind == DeviceKind.Cloud ? $"Cloud · {stateLabel}" : $"{peer.Kind} · {stateLabel}";
    }

    private void ThrowIfDisposed() => ObjectDisposedException.ThrowIf(_disposed, this);
}
