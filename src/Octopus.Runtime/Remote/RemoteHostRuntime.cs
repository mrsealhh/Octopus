using System.Diagnostics;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Reflection;
using Octopus.Platform;
using Octopus.Remote.Client;
using Octopus.Remote.Host;
using Octopus.Remote.Protocol;
using Octopus.Remote.Relay;
using Octopus.Remote.Security;
using Octopus.Remote.Transport;
using Octopus.Runtime;
using Octopus.Storage;

namespace Octopus.App.Remote;

/// <summary>Optional lifecycle hook implemented by host workspaces that run a periodic agent rescan loop while hosting is active.</summary>
public interface IHostAgentRescanController
{
    void StartAgentRescanLoop();
    void StopAgentRescanLoop();
}

/// <summary>
/// The host side of remote operation inside the app: this computer's device key, its list of paired devices, and the
/// service that lets them in, kept in line with the settings. Nothing is made until it is first needed (a computer
/// that never turns remote access on gets no key and no file).
/// </summary>
public sealed class RemoteHostRuntime : IDisposable
{
    private readonly ISettingsStore _settings;
    private readonly RemoteIdentityProvider _identity;
    private readonly IHostWorkspaceRuntime _workspace;
    private readonly HelloMessage _hello;
    private readonly SemaphoreSlim _starting = new(1, 1);
    private readonly SemaphoreSlim _applying = new(1, 1);
    private readonly SemaphoreSlim _passwordGate = new(1, 1);
    private readonly Lock _autoTrustGate = new();
    /// <summary>The keystore entry of the access password (design/16).</summary>
    internal const string AccessPasswordName = "access-password";
    private string? _accessPassword;
    private readonly RelayAccess? _relay;
    private readonly IAppNapInhibitor? _appNapInhibitor;
    private readonly SystemConnectivityMonitor _connectivity;
    private readonly bool _ownsConnectivity;
    private RemoteHostService? _service;
    private RelayHostLink? _relayLink;
    // The relay and the account the link was made for: another address or another account means another link.
    private (Uri Url, string AccountId)? _relayLinkFor;
    private int _monitorsStarted;
    private int _disposed;

    public RemoteHostRuntime(
        ISettingsStore settings,
        RemoteIdentityProvider identity,
        IHostWorkspaceRuntime workspace,
        RelayAccess? relay = null,
        HelloMessage? hello = null,
        Func<bool>? isDark = null,
        IAppNapInhibitor? appNapInhibitor = null,
        SystemConnectivityMonitor? connectivityMonitor = null)
    {
        _relay = relay;
        _appNapInhibitor = appNapInhibitor;
        _connectivity = connectivityMonitor ?? new SystemConnectivityMonitor();
        _ownsConnectivity = connectivityMonitor is null;
        _settings = settings;
        _identity = identity;
        _workspace = workspace;
        _hello = hello ?? Hello;
        // Signed in, signed out, or signed out by the relay: the standing connection follows, whether or not the
        // settings page is open.
        relay?.Changed += OnRelayAccessChanged;
        if (isDark is not null)
        {
            workspace.IsDark = isDark;
        }
    }

    /// <summary>Raised when an OS network change or system wake jump is observed, so outbound clients can probe too.</summary>
    public event Action? SystemConnectivityChanged;

    /// <summary>The service, once something needed it.</summary>
    public RemoteHostService? Service => _service;

    /// <summary>Whether any hosted agent conversation is currently running an active turn.</summary>
    public bool HasActiveAgentTurns => _workspace.HasActiveAgentTurns;

    /// <summary>Reports cloud host activity (<c>busy</c>, <c>lastInputAt</c>) and runtime version metadata to the relay when online.</summary>
    public Task ReportRelayActivityAsync(
        bool busy,
        DateTimeOffset lastInputAt,
        CancellationToken cancellationToken = default,
        string? hostVersion = null,
        bool? hotUpdateSupported = null,
        string? baseImageVersion = null,
        string? hostArch = null) =>
        _relayLink is { } link
            ? link.ReportActivityAsync(busy, lastInputAt, cancellationToken, hostVersion, hotUpdateSupported, baseImageVersion, hostArch)
            : Task.CompletedTask;

    /// <summary>Reports isolated hot-update status to the relay when online.</summary>
    public Task ReportRelayHostUpdateStatusAsync(
        string state,
        string? version = null,
        string? error = null,
        CancellationToken cancellationToken = default) =>
        _relayLink is { } link
            ? link.ReportHostUpdateStatusAsync(state, version, error, cancellationToken)
            : Task.CompletedTask;

    /// <summary>Reports remote device update status (with correlation request id) to the relay when online.</summary>
    public Task ReportRelayDeviceUpdateStatusAsync(
        string state,
        string? version = null,
        string? error = null,
        string? requestId = null,
        CancellationToken cancellationToken = default) =>
        _relayLink is { } link
            ? link.ReportHostUpdateStatusAsync(state, version, error, cancellationToken, requestId)
            : Task.CompletedTask;

    /// <summary>Optional capability check indicating whether this build can perform self-updates when remotely triggered.</summary>
    public Func<bool>? CanAcceptRemoteUpdate { get; set; }

    /// <summary>Re-announces the current host feature set to the relay when an opt-in capability changes.</summary>
    public Task AnnounceFeaturesAsync() =>
        _relayLink is { } link ? link.AnnounceFeaturesAsync() : Task.CompletedTask;

    /// <summary>
    /// Optional async policy invoked for an unpaired peer (used by cloud hosts to trust devices of the same account).
    /// Applied to the host service immediately if already created, or when first created.
    /// </summary>
    public Func<DevicePublicKey, DeviceDescription, CancellationToken, Task<bool>>? AutoTrustPeer
    {
        get { lock (_autoTrustGate) return _autoTrustPeer; }
        set
        {
            lock (_autoTrustGate)
            {
                _autoTrustPeer = value;
                if (_service is { } service) service.AutoTrustPeer = value;
            }
        }
    }
    private Func<DevicePublicKey, DeviceDescription, CancellationToken, Task<bool>>? _autoTrustPeer;
    private HostTeamAuthenticator? _teamAuthenticator;
    private TeamGatewayLoopbackProxy? _teamGatewayProxy;

    /// <summary>Optional Team Mode ECDSA P-256 authenticator (set by <c>Octopus.Host</c> when running a team shared cloud machine).</summary>
    public HostTeamAuthenticator? TeamAuthenticator
    {
        get { lock (_autoTrustGate) return _teamAuthenticator; }
        set
        {
            lock (_autoTrustGate)
            {
                _teamAuthenticator = value;
                if (_service is { } service) service.TeamAuthenticator = value;
                if (!string.IsNullOrWhiteSpace(value?.ExpectedTeamId))
                {
                    _workspace.HostTeamId = value.ExpectedTeamId;
                }
            }
        }
    }

    /// <summary>Optional Team Mode host-side loopback inference proxy.</summary>
    public TeamGatewayLoopbackProxy? TeamGatewayProxy
    {
        get { lock (_autoTrustGate) return _teamGatewayProxy; }
        set
        {
            lock (_autoTrustGate)
            {
                _teamGatewayProxy = value;
                if (_service is { } service) service.TeamGatewayProxy = value;
                if (!string.IsNullOrWhiteSpace(value?.TeamId))
                {
                    _workspace.HostTeamId = value.TeamId;
                }
            }
        }
    }

    /// <summary>Why listening did not start, as the system said it; null when it did or was not asked to.</summary>
    public string? ListenError { get; private set; }

    /// <summary>How the connection to the relay is doing; null while this computer is not to be reached through one.</summary>
    public RelayLinkState? RelayState => _relayLink?.State;

    /// <summary>Why this computer is not reachable through the relay, in the relay client's words; null when it is, or is not meant to be.</summary>
    public string? RelayError => _relayLink is { State: RelayLinkState.Failed } link ? link.Error : null;

    /// <summary>What a device is given to reach this computer through the relay; null while it is not registered there.</summary>
    public string? RelayAddress => _relayLink is { State: RelayLinkState.Online } && _service is { } service ? RemoteHostConnections.RelayAddress(service.Identity.Id).ToString() : null;

    /// <summary>The listening state, the relay's state or an error changed. Raised on any thread.</summary>
    public event Action? Changed;
    /// <summary>Raised when the relay reports that an account device was removed and should be disconnected immediately.</summary>
    public event Action<string>? RelayDeviceRemoved;
    /// <summary>Raised when the relay reports that a team member was offboarded (<c>(teamId, accountId)</c>).</summary>
    public event Action<string, string>? RelayTeamMemberRevoked;
    /// <summary>Raised when an authenticated team member presents a ticket with an <c>enforcedPolicyHash</c> (<c>(teamId, enforcedPolicyHash)</c>).</summary>
    public event Action<string, string?>? TeamPolicyHashObserved;
    /// <summary>Raised when the relay warns that this cloud host is approaching idle auto-hibernation.</summary>
    public event Action<int>? RelayIdleWarning;
    /// <summary>Raised when the relay instructs this cloud host to apply an isolated in-place hot update.</summary>
    public event Action<RelayHostUpdateRequest>? RelayHostUpdateRequested;
    /// <summary>Raised when the web console triggers a remote update on this opted-in device.</summary>
    public event Action<RelayDeviceUpdateRequest>? RelayDeviceUpdateRequested;

    /// <summary>The name other devices see: the one from the settings, or the computer's.</summary>
    public string DeviceName => string.IsNullOrWhiteSpace(_settings.Current.Remote.DeviceName) ? Environment.MachineName : _settings.Current.Remote.DeviceName!.Trim();

    private static string ResolveAppVersion() =>
        (Assembly.GetEntryAssembly() ?? typeof(RemoteHostRuntime).Assembly).GetName().Version is { } v
            ? $"{v.Major}.{v.Minor}.{v.Build}"
            : "0.0.0";

    private static HelloMessage s_hello = new()
    {
        Protocol = RemoteProtocol.Version,
        MinProtocol = RemoteProtocol.Version,
        MaxProtocol = RemoteProtocol.LatestVersion,
        AppVersion = ResolveAppVersion(),
        Capabilities =
        [
            RemoteMethods.CapabilityWorkspace, RemoteMethods.CapabilityNativeSnapshot, RemoteMethods.CapabilityFiles,
            RemoteMethods.CapabilityGit, RemoteMethods.CapabilitySizeRelease, RemoteMethods.CapabilityBrowse,
            RemoteMethods.CapabilityWorkspaces, RemoteMethods.CapabilityWorkspacesV2, RemoteMethods.CapabilityAcpGui, RemoteMethods.CapabilityAcpV2, RemoteMethods.CapabilityAcpMentions, RemoteMethods.CapabilityAcpSwitchAgent,
            RemoteMethods.CapabilityAcpCollabCancel, RemoteMethods.CapabilityCollabRemote, RemoteMethods.CapabilityCollabStopReasons, RemoteMethods.CapabilitySubagents,
            RemoteMethods.CapabilityUpload,
            RemoteMethods.CapabilityAcpHistory,
            RemoteMethods.CapabilitySystemMetrics, RemoteMethods.CapabilitySystemSignal, RemoteMethods.CapabilityProcessRun,
            RemoteMethods.CapabilityProtocolV2, RemoteMethods.CapabilityCompression, RemoteMethods.CapabilityFileStream,
            RemoteMethods.CapabilityLsp,
            RemoteMethods.CapabilitySessionResume, RemoteMethods.CapabilityTransportQuic, RemoteMethods.CapabilityTransportP2p,
            RemoteMethods.CapabilityTransportMigrate, RemoteMethods.CapabilityProjectIcons, RemoteMethods.CapabilityProjectGroups,
            RemoteMethods.CapabilityBots, RemoteMethods.CapabilityBotGroups, RemoteMethods.CapabilityLlmTunnel,
            RemoteMethods.CapabilityAcpInbox, RemoteMethods.CapabilityUsageSummary,
            RemoteMethods.CapabilitySshTunnels, RemoteMethods.CapabilityHostSettings, RemoteMethods.CapabilityHostConfigSync,
            RemoteMethods.CapabilityBotCreateModel, RemoteMethods.CapabilityAgentModelDiscovery, RemoteMethods.CapabilityBotAvatars, RemoteMethods.CapabilityConditionalBotFileWrite, RemoteMethods.CapabilityBotWorkItems, RemoteMethods.CapabilityBotChannels, RemoteMethods.CapabilityCrossHostBotGroups,
        ],
        TerminalBuild = null,
        Transport = TransportNegotiation.CreateDefault(),
    };

    /// <summary>What this app says about itself to a device: its version, what it can do, and its terminal library's build.</summary>
    public static HelloMessage Hello => Volatile.Read(ref s_hello);

    /// <summary>Populates <see cref="HelloMessage.TerminalBuild"/> from the desktop terminal assembly without coupling <c>Octopus.Runtime</c> to <c>TKCode.Arc.Terminal</c>.</summary>
    public static void ConfigureDesktopTerminalBuild(string? terminalBuild)
    {
        if (string.IsNullOrEmpty(terminalBuild)) return;
        var current = Volatile.Read(ref s_hello);
        Volatile.Write(ref s_hello, new HelloMessage
        {
            Protocol = current.Protocol,
            MinProtocol = current.MinProtocol,
            MaxProtocol = current.MaxProtocol,
            AppVersion = current.AppVersion,
            Capabilities = current.Capabilities,
            TerminalBuild = terminalBuild,
            Transport = current.Transport,
        });
    }

    /// <summary>Adds a capability only some hosts have (the desktop app lists backends and applies them; headless hosts do not).</summary>
    public static void AdvertiseCapability(string capability)
    {
        var current = Volatile.Read(ref s_hello);
        if (current.Capabilities.Contains(capability)) return;
        Volatile.Write(ref s_hello, new HelloMessage
        {
            Protocol = current.Protocol,
            MinProtocol = current.MinProtocol,
            MaxProtocol = current.MaxProtocol,
            AppVersion = current.AppVersion,
            Capabilities = [.. current.Capabilities, capability],
            TerminalBuild = current.TerminalBuild,
            Transport = current.Transport,
        });
    }

    /// <summary>The service, made on first use: the device key is read from the keystore (or made), the paired devices from their file.</summary>
    public async Task<RemoteHostService> GetAsync()
    {
        if (_service is { } ready) return ready;
        await _starting.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_service is { } made) return made;
            var identity = await _identity.GetAsync().ConfigureAwait(false);
            var devices = new PairedPeerStore(Path.Combine(_identity.Folder, "devices.json"));
            var service = new RemoteHostService(identity, () => new DeviceDescription(DeviceName, DeviceKind.Desktop), devices, _workspace, _hello);
            service.PasswordAccessSuspendedChanged += OnPasswordAccessChanged;
            service.TeamPolicyHashObserved += OnTeamPolicyHashObserved;
            var password = await LoadAccessPasswordAsync().ConfigureAwait(false);
            if (_settings.Current.Remote.PasswordAccessEnabled) service.SetAccessPassword(password);
            lock (_autoTrustGate)
            {
                service.AutoTrustPeer = _autoTrustPeer;
                service.TeamAuthenticator = _teamAuthenticator;
                service.TeamGatewayProxy = _teamGatewayProxy;
                _service = service;
            }
            return service;
        }
        finally
        {
            _starting.Release();
        }
    }

    /// <summary>
    /// Makes the state what the settings say: starts or stops listening on the local network, and connects to the relay
    /// or leaves it.
    /// </summary>
    public async Task ApplyAsync()
    {
        await _applying.WaitAsync().ConfigureAwait(false);
        try
        {
            await ApplyLanAsync().ConfigureAwait(false);
            await ApplyPasswordAsync().ConfigureAwait(false);
            await ApplyRelayAsync().ConfigureAwait(false);
            var hostingActive = _settings.Current.Remote is { LanEnabled: true } or { RelayHostEnabled: true };
            _appNapInhibitor?.SetActive(hostingActive, IAppNapInhibitor.DefaultReason);
            if (hostingActive)
            {
                EnsureSystemMonitorsStarted();
                if (_workspace is IHostAgentRescanController rescan) rescan.StartAgentRescanLoop();
            }
            else if (_workspace is IHostAgentRescanController rescan)
            {
                rescan.StopAgentRescanLoop();
            }
        }
        finally
        {
            _applying.Release();
        }
        Changed?.Invoke();
    }

    private async Task ApplyLanAsync()
    {
        var remote = _settings.Current.Remote;
        if (!remote.LanEnabled)
        {
            ListenError = null;
            if (_service is { } idle) await idle.StopLanAsync().ConfigureAwait(false);
            return;
        }
        var service = await GetAsync().ConfigureAwait(false);
        try
        {
            service.StartLan(remote.LanPort);
            ListenError = null;
        }
        catch (SocketException e)
        {
            ListenError = e.Message;
        }
    }

    // The standing connection to the relay: there while the switch is on, a relay is set up and this computer is
    // signed in to it, and made anew when the address or the account changed. Who comes through it is served like any
    // device that connects.
    private async Task ApplyRelayAsync()
    {
        (Uri Url, string AccountId)? wanted = null;
        if (_relay is { } relay && _settings.Current.Remote.RelayHostEnabled)
        {
            await relay.LoadAsync().ConfigureAwait(false);
            if (Octopus.Remote.Relay.RelayAccountClient.ParseUrl(relay.Url) is { } url && relay.Account is { } account) wanted = (url, account.Id);
        }
        if (_relayLink is { } current && wanted != _relayLinkFor)
        {
            (_relayLink, _relayLinkFor) = (null, null);
            current.Changed -= OnRelayChanged;
            current.Diagnostic -= OnRelayDiagnostic;
            current.DeviceRemoved -= OnRelayDeviceRemoved;
            current.TeamMemberRevoked -= OnRelayTeamMemberRevoked;
            current.IdleWarning -= OnRelayIdleWarning;
            current.HostUpdateRequested -= OnRelayHostUpdateRequested;
            current.DeviceUpdateRequested -= OnRelayDeviceUpdateRequested;
            await current.DisposeAsync().ConfigureAwait(false);
        }
        if (wanted is null || _relayLink is not null) return;
        var service = await GetAsync().ConfigureAwait(false);
        // The link asks for a token each time it connects: they live for minutes, the link for as long as the app.
        var link = new RelayHostLink((fresh, cancellationToken) => _relay!.GetAsync(fresh, cancellationToken), service.Identity, () => DeviceName, transport => service.ServeAsync(transport))
        {
            Features = RelayFeatures,
        };
        link.Changed += OnRelayChanged;
        link.Diagnostic += OnRelayDiagnostic;
        link.DeviceRemoved += OnRelayDeviceRemoved;
        link.TeamMemberRevoked += OnRelayTeamMemberRevoked;
        link.IdleWarning += OnRelayIdleWarning;
        link.HostUpdateRequested += OnRelayHostUpdateRequested;
        link.DeviceUpdateRequested += OnRelayDeviceUpdateRequested;
        (_relayLink, _relayLinkFor) = (link, wanted);
        link.Start();
    }

    private static void OnRelayDiagnostic(string message) => Trace.TraceInformation($"[RemoteHost] {message}");

    private void EnsureSystemMonitorsStarted()
    {
        if (Interlocked.Exchange(ref _monitorsStarted, 1) != 0) return;
        _connectivity.ConnectivityChanged += OnConnectivityEvent;
        _connectivity.EnsureStarted();
    }

    private void OnConnectivityEvent(string reason)
    {
        Trace.TraceInformation($"[RemoteHost] Connectivity event ({reason}); nudging relay host link.");
        _relayLink?.NudgeReconnect();
        try { SystemConnectivityChanged?.Invoke(); }
        catch { }
    }

    private void OnRelayDeviceRemoved(string deviceId)
    {
        if (_service is { } service)
        {
            _ = Task.Run(async () =>
            {
                try { await service.DisconnectDeviceAsync(deviceId).ConfigureAwait(false); }
                catch { }
            });
        }
        RelayDeviceRemoved?.Invoke(deviceId);
    }

    private void OnRelayTeamMemberRevoked(string teamId, string accountId)
    {
        if (_service is { } service)
        {
            _ = Task.Run(async () =>
            {
                try { await service.RevokeTeamMemberAsync(teamId, accountId).ConfigureAwait(false); }
                catch { }
            });
        }
        RelayTeamMemberRevoked?.Invoke(teamId, accountId);
    }

    private void OnTeamPolicyHashObserved(string teamId, string? policyHash) =>
        TeamPolicyHashObserved?.Invoke(teamId, policyHash);
    private void OnRelayIdleWarning(int secondsRemaining) => RelayIdleWarning?.Invoke(secondsRemaining);
    private void OnRelayHostUpdateRequested(RelayHostUpdateRequest request) => RelayHostUpdateRequested?.Invoke(request);
    private void OnRelayDeviceUpdateRequested(RelayDeviceUpdateRequest request) => RelayDeviceUpdateRequested?.Invoke(request);

    private void OnRelayChanged()
    {
        if (_service is { StunServer: null } service && _relayLink?.ServerInfo is { StunServers.Count: > 0 } info)
        {
            _ = ApplyRelayStunAsync(service, info);
        }
        Changed?.Invoke();
    }

    private static async Task ApplyRelayStunAsync(RemoteHostService service, RelayServerInfo info)
    {
        try
        {
            if (await info.ResolveStunEndPointAsync().ConfigureAwait(false) is { } stun)
            {
                service.StunServer ??= stun;
            }
        }
        catch (Exception)
        {
        }
    }

    // ---- the access password (design/16-账号设备与访问密码.md) ----

    /// <summary>This computer's access password, normalized (<see cref="AccessPassword.Normalize"/>); made and kept in the keystore the first time.</summary>
    public async Task<string> GetAccessPasswordAsync()
    {
        await GetAsync().ConfigureAwait(false);
        return await LoadAccessPasswordAsync().ConfigureAwait(false);
    }

    /// <summary>True while the service takes passwords: the setting is on and it was not suspended after too many wrong ones.</summary>
    public bool AcceptsPassword => _service?.AcceptsPassword == true;

    /// <summary>Password access was suspended after too many wrong passwords.</summary>
    public bool PasswordAccessSuspended => _service?.PasswordAccessSuspended == true;

    /// <summary>
    /// Replaces the access password with one the person chose (eight letters and digits; throws
    /// <see cref="ArgumentException"/> otherwise) or, with null, with a new random one. With <paramref name="revokeOld"/>,
    /// the devices that came in with a password are forgotten and cut off. Returns the new password.
    /// </summary>
    public async Task<string> ChangeAccessPasswordAsync(string? typed, bool revokeOld)
    {
        var password = typed is null ? AccessPassword.Generate() : AccessPassword.Normalize(typed) ?? throw new ArgumentException("An access password is eight letters and digits.", nameof(typed));
        var service = await GetAsync().ConfigureAwait(false);
        await _passwordGate.WaitAsync().ConfigureAwait(false);
        try
        {
            await _identity.SaveSecretAsync(AccessPasswordName, password).ConfigureAwait(false);
            _accessPassword = password;
        }
        finally
        {
            _passwordGate.Release();
        }
        if (_settings.Current.Remote.PasswordAccessEnabled) service.SetAccessPassword(password);
        if (revokeOld) await service.RevokePasswordDevicesAsync().ConfigureAwait(false);
        OnPasswordAccessChanged();
        return password;
    }

    /// <summary>Takes passwords again after a suspension.</summary>
    public void ResumePasswordAccess()
    {
        _service?.ResumePasswordAccess();
        OnPasswordAccessChanged();
    }

    /// <summary>What this host tells the relay it offers, for the account's device list.</summary>
    private IReadOnlyList<string> RelayFeatures()
    {
        List<string> features = [with(capacity: 5), RelayHostFeatures.ProtocolV2, RelayHostFeatures.P2p];
        if (QuicMessageTransport.IsSupported) features.Add(RelayHostFeatures.Quic);
        if (AcceptsPassword) features.Add(RelayHostFeatures.PasswordAccess);
        if (_settings.Current.Updates.AllowRemoteUpdate && (CanAcceptRemoteUpdate?.Invoke() ?? false))
        {
            features.Add(RelayHostFeatures.RemoteUpdate);
        }
        return features;
    }

    private void OnPasswordAccessChanged()
    {
        if (_relayLink is { } link) _ = link.AnnounceFeaturesAsync();
        Changed?.Invoke();
    }

    // The service follows the setting: off takes the password away from it, on gives it back.
    private async Task ApplyPasswordAsync()
    {
        if (_service is not { } service) return;
        var wanted = _settings.Current.Remote.PasswordAccessEnabled ? await LoadAccessPasswordAsync().ConfigureAwait(false) : null;
        if (service.AccessPassword == wanted) return;
        service.SetAccessPassword(wanted);
        OnPasswordAccessChanged();
    }

    private async Task<string> LoadAccessPasswordAsync()
    {
        if (_accessPassword is { } known) return known;
        await _passwordGate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_accessPassword is { } loaded) return loaded;
            var stored = AccessPassword.Normalize(await _identity.LoadSecretAsync(AccessPasswordName).ConfigureAwait(false));
            if (stored is null)
            {
                stored = AccessPassword.Generate();
                await _identity.SaveSecretAsync(AccessPasswordName, stored).ConfigureAwait(false);
            }
            return _accessPassword = stored;
        }
        finally
        {
            _passwordGate.Release();
        }
    }

    private void OnRelayAccessChanged() => _ = FollowRelayAsync();

    private async Task FollowRelayAsync()
    {
        try
        {
            await ApplyAsync().ConfigureAwait(false);
        }
        catch (Exception e) when (e is IOException or InvalidOperationException or ObjectDisposedException)
        {
        }
        Changed?.Invoke();
    }

    /// <summary>Where a device of the local network reaches this host: prioritized private IPv4 addresses of this computer; empty while not listening.</summary>
    public IReadOnlyList<string> LanAddresses()
    {
        if (_service?.LanPort is not { } port) return [];
        var candidates = new List<LanCandidate>();
        try
        {
            foreach (var network in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (network.OperationalStatus != OperationalStatus.Up || network.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
                var properties = network.GetIPProperties();
                var hasGateway = properties.GatewayAddresses.Any(g => g.Address.AddressFamily == AddressFamily.InterNetwork && !IPAddress.Any.Equals(g.Address));
                foreach (var address in properties.UnicastAddresses)
                {
                    if (address.Address.AddressFamily == AddressFamily.InterNetwork && LocalNetwork.IsLocal(address.Address))
                    {
                        candidates.Add(new LanCandidate(address.Address, network.Name, network.Description, network.NetworkInterfaceType, hasGateway));
                    }
                }
            }
        }
        catch (NetworkInformationException) { }
        var selected = SelectLanAddresses(candidates, port);
        return selected.Count > 0 ? selected : [$"ws://{IPAddress.Loopback}:{port}"];
    }

    internal readonly record struct LanCandidate(IPAddress Address, string Name, string Description, NetworkInterfaceType InterfaceType, bool HasGateway);

    /// <summary>
    /// Ranks reachable physical LAN interfaces ahead of Tailscale mesh addresses and other virtual bridges/tunnels
    /// (Docker, VMware, WSL, VPN), preserving Tailscale/CGNAT addresses alongside physical LAN addresses while
    /// dropping link-local or unrelated virtual-only addresses when real LAN/Tailscale interfaces are available.
    /// </summary>
    internal static IReadOnlyList<string> SelectLanAddresses(IEnumerable<LanCandidate> candidates, int port, int maxAddresses = 4)
    {
        var list = candidates
            .Where(c => c.Address.AddressFamily == AddressFamily.InterNetwork && LocalNetwork.IsLocal(c.Address) && !IPAddress.IsLoopback(c.Address))
            .DistinctBy(c => c.Address)
            .ToList();
        if (list.Count == 0) return [];

        static bool IsLinkLocal(IPAddress ip)
        {
            Span<byte> b = stackalloc byte[4];
            return ip.TryWriteBytes(b, out _) && b[0] == 169 && b[1] == 254;
        }

        static bool IsCgnat(IPAddress ip)
        {
            Span<byte> b = stackalloc byte[4];
            return ip.TryWriteBytes(b, out _) && b[0] == 100 && (b[1] & 0xC0) == 64;
        }

        static bool IsTailscale(LanCandidate c) =>
            IsCgnat(c.Address)
            || ContainsAny(c.Name, "tailscale")
            || ContainsAny(c.Description, "tailscale");

        static bool IsVirtual(LanCandidate c)
        {
            if (c.InterfaceType is NetworkInterfaceType.Tunnel or NetworkInterfaceType.Loopback) return true;
            var name = c.Name;
            var desc = c.Description;
            return ContainsAny(name, "docker", "br-", "veth", "virbr", "vmnet", "vbox", "utun", "awdl", "llw", "bridge", "tailscale", "wg", "tun", "tap", "wsl", "vethernet")
                || ContainsAny(desc, "virtual", "vmware", "virtualbox", "hyper-v", "wsl", "docker", "loopback", "tunnel", "vpn", "wireguard", "tailscale", "zerotier");
        }

        static bool ContainsAny(string text, params ReadOnlySpan<string> needles)
        {
            foreach (var needle in needles)
            {
                if (text.Contains(needle, StringComparison.OrdinalIgnoreCase)) return true;
            }
            return false;
        }

        static int Rank(LanCandidate c)
        {
            var score = 0;
            if (!IsVirtual(c)) score += 100;
            else if (IsTailscale(c)) score += 20;
            if (c.HasGateway) score += 50;
            if (!IsLinkLocal(c.Address)) score += 25;
            if (c.InterfaceType is NetworkInterfaceType.Wireless80211 or NetworkInterfaceType.Ethernet) score += 10;
            return score;
        }

        var preferred = list.Where(c => (!IsVirtual(c) || IsTailscale(c)) && !IsLinkLocal(c.Address)).ToList();
        var pool = preferred.Count > 0 ? preferred : list;
        return pool
            .OrderByDescending(Rank)
            .ThenBy(c => c.Address.ToString(), StringComparer.Ordinal)
            .Take(maxAddresses)
            .Select(c => $"ws://{c.Address}:{port}")
            .ToList();
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        // At exit: devices are cut off and the port is given back; nothing waits for them.
        if (Interlocked.Exchange(ref _monitorsStarted, 0) == 1)
        {
            _connectivity.ConnectivityChanged -= OnConnectivityEvent;
        }
        if (_ownsConnectivity)
        {
            _connectivity.Dispose();
        }
        if (_workspace is IHostAgentRescanController rescan) rescan.StopAgentRescanLoop();
        _appNapInhibitor?.SetActive(false);
        _relay?.Changed -= OnRelayAccessChanged;
        if (_service is { } running)
        {
            running.PasswordAccessSuspendedChanged -= OnPasswordAccessChanged;
            running.TeamPolicyHashObserved -= OnTeamPolicyHashObserved;
        }
        if (_relayLink is { } link) _ = link.DisposeAsync().AsTask();
        if (_service is { } service) _ = service.DisposeAsync().AsTask();
        _workspace.Dispose();
    }
}
