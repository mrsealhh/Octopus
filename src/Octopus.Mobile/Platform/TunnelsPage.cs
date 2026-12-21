using System.Globalization;
using AwA.Arc;
using AwA.Arc.Mobile;
using AwAUI.UI;
using Octopus.Mobile.Localization;
using Octopus.Mobile.Shell;
using Octopus.Mobile.Workspace;
using MobileButton = AwA.Arc.Mobile.Button;
using MobileButtonVariant = AwA.Arc.Mobile.ButtonVariant;

namespace Octopus.Mobile.Platform;

/// <summary>
/// Remote SSH Hosts &amp; Port-Forwarding Tunnels page supporting Start, Stop, Create, Delete, and SSH host test.
/// </summary>
public sealed class TunnelsPage : Component
{
    private RemoteHost? _selectedHost;
    private IReadOnlyList<RemoteSshHost> _sshHosts = [];
    private List<RemoteTunnel> _tunnels = [];
    private bool _isLoading;
    private bool _createOpen;
    private string _newName = string.Empty;
    private string _newSshHost = string.Empty;
    private string _newKind = "local";
    private string _newBindAddress = "127.0.0.1";
    private string _newListenPort = "8080";
    private string _newTargetHost = "127.0.0.1";
    private string _newTargetPort = "8080";
    private string? _statusBanner;
    private string? _errorText;

    public RemoteHost? Host { get; set; }
    public IRemoteWorkspace? Workspace { get; set; }
    public INavigator? Navigator { get; set; }
    public MobileSafeAreaState? SafeArea { get; set; }

    public IReadOnlyList<RemoteSshHost> SshHosts => _sshHosts;
    public IReadOnlyList<RemoteTunnel> Tunnels => _tunnels;
    public string? StatusBanner => _statusBanner;
    public string? ErrorText => _errorText;

    protected override void OnMount()
    {
        var workspace = Workspace ?? MobileHost.Workspace;
        _selectedHost = Host ?? workspace.Hosts.FirstOrDefault(static h => h.IsPaired && h.IsOnline);
        SafeArea?.SafeAreaChanged += OnSafeAreaChanged;
        _ = RefreshAsync();
    }

    protected override void OnUnmount()
    {
        SafeArea?.SafeAreaChanged -= OnSafeAreaChanged;
    }

    private void OnSafeAreaChanged(AwAUI.Platform.Thickness _) { if (IsMounted) Invalidate(); }

    public async Task RefreshAsync(CancellationToken cancellationToken = default)
    {
        var workspace = Workspace ?? MobileHost.Workspace;
        var host = _selectedHost ?? Host ?? workspace.Hosts.FirstOrDefault(static h => h.IsPaired && h.IsOnline);
        if (host is null)
        {
            MobileUiDispatcher.Post(() =>
            {
                _sshHosts = [];
                _tunnels = [];
                _isLoading = false;
                if (IsMounted) Invalidate();
            });
            return;
        }

        _selectedHost = host;
        _isLoading = true;
        _errorText = null;
        if (IsMounted) Invalidate();

        try
        {
            var hostsTask = workspace.ListSshHostsAsync(host, cancellationToken);
            var tunnelsTask = workspace.ListTunnelsAsync(host, cancellationToken);
            await Task.WhenAll(hostsTask, tunnelsTask).ConfigureAwait(false);
            var hosts = await hostsTask.ConfigureAwait(false);
            var tunnels = await tunnelsTask.ConfigureAwait(false);

            MobileUiDispatcher.Post(() =>
            {
                _sshHosts = hosts;
                _tunnels = [.. tunnels];
                if (string.IsNullOrWhiteSpace(_newSshHost) && hosts.Count > 0)
                {
                    _newSshHost = hosts[0].Alias;
                }
                _isLoading = false;
                if (IsMounted) Invalidate();
            });
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or TimeoutException)
        {
            MobileUiDispatcher.Post(() =>
            {
                _errorText = ex.Message;
                _isLoading = false;
                if (IsMounted) Invalidate();
            });
        }
    }

    public async Task TestSshHostAsync(string alias, CancellationToken cancellationToken = default)
    {
        var host = _selectedHost ?? Host;
        if (host is null || string.IsNullOrWhiteSpace(alias)) return;
        var workspace = Workspace ?? MobileHost.Workspace;
        try
        {
            var res = await workspace.TestSshHostAsync(host, alias, cancellationToken).ConfigureAwait(false);
            MobileUiDispatcher.Post(() =>
            {
                _statusBanner = $"{alias}: {res.Detail}";
                _errorText = null;
                if (IsMounted) Invalidate();
            });
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or TimeoutException)
        {
            MobileUiDispatcher.Post(() =>
            {
                _errorText = ex.Message;
                if (IsMounted) Invalidate();
            });
        }
    }

    public async Task StartTunnelAsync(RemoteTunnel tunnel, CancellationToken cancellationToken = default)
    {
        var host = _selectedHost ?? Host;
        if (host is null) return;
        var workspace = Workspace ?? MobileHost.Workspace;
        try
        {
            var updated = await workspace.StartTunnelAsync(host, tunnel.ProjectId, tunnel.TunnelId, cancellationToken).ConfigureAwait(false);
            MobileUiDispatcher.Post(() =>
            {
                ReplaceTunnel(updated);
                _errorText = null;
                if (IsMounted) Invalidate();
            });
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or TimeoutException)
        {
            MobileUiDispatcher.Post(() =>
            {
                _errorText = ex.Message;
                if (IsMounted) Invalidate();
            });
        }
    }

    public async Task StopTunnelAsync(RemoteTunnel tunnel, CancellationToken cancellationToken = default)
    {
        var host = _selectedHost ?? Host;
        if (host is null) return;
        var workspace = Workspace ?? MobileHost.Workspace;
        try
        {
            var updated = await workspace.StopTunnelAsync(host, tunnel.ProjectId, tunnel.TunnelId, cancellationToken).ConfigureAwait(false);
            MobileUiDispatcher.Post(() =>
            {
                ReplaceTunnel(updated);
                _errorText = null;
                if (IsMounted) Invalidate();
            });
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or TimeoutException)
        {
            MobileUiDispatcher.Post(() =>
            {
                _errorText = ex.Message;
                if (IsMounted) Invalidate();
            });
        }
    }

    public async Task DeleteTunnelAsync(RemoteTunnel tunnel, CancellationToken cancellationToken = default)
    {
        var host = _selectedHost ?? Host;
        if (host is null) return;
        var workspace = Workspace ?? MobileHost.Workspace;
        try
        {
            await workspace.DeleteTunnelAsync(host, tunnel.ProjectId, tunnel.TunnelId, cancellationToken).ConfigureAwait(false);
            MobileUiDispatcher.Post(() =>
            {
                _tunnels.RemoveAll(t => string.Equals(t.TunnelId, tunnel.TunnelId, StringComparison.Ordinal));
                _errorText = null;
                if (IsMounted) Invalidate();
            });
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or TimeoutException)
        {
            MobileUiDispatcher.Post(() =>
            {
                _errorText = ex.Message;
                if (IsMounted) Invalidate();
            });
        }
    }

    public async Task<RemoteTunnel?> CreateTunnelAsync(CreateRemoteTunnelRequest request, CancellationToken cancellationToken = default)
    {
        var host = _selectedHost ?? Host;
        if (host is null) return null;
        var workspace = Workspace ?? MobileHost.Workspace;
        try
        {
            var created = await workspace.CreateTunnelAsync(host, request, cancellationToken).ConfigureAwait(false);
            MobileUiDispatcher.Post(() =>
            {
                _tunnels.Insert(0, created);
                _createOpen = false;
                _newName = string.Empty;
                _errorText = null;
                if (IsMounted) Invalidate();
            });
            return created;
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or TimeoutException)
        {
            MobileUiDispatcher.Post(() =>
            {
                _errorText = ex.Message;
                if (IsMounted) Invalidate();
            });
            return null;
        }
    }

    private void ReplaceTunnel(RemoteTunnel updated)
    {
        for (var i = 0; i < _tunnels.Count; i++)
        {
            if (string.Equals(_tunnels[i].TunnelId, updated.TunnelId, StringComparison.Ordinal))
            {
                _tunnels[i] = updated;
                return;
            }
        }
        _tunnels.Insert(0, updated);
    }

    private Task SubmitNewTunnelAsync()
    {
        if (string.IsNullOrWhiteSpace(_newSshHost)
            || !int.TryParse(_newListenPort, NumberStyles.Integer, CultureInfo.InvariantCulture, out var listenPort)
            || !int.TryParse(_newTargetPort, NumberStyles.Integer, CultureInfo.InvariantCulture, out var targetPort)
            || listenPort is < 1 or > 65535
            || targetPort is < 1 or > 65535)
        {
            _errorText = MobileLangResources.Get(MobileLangResourceKind.TunnelsInvalidInput);
            if (IsMounted) Invalidate();
            return Task.CompletedTask;
        }

        var request = new CreateRemoteTunnelRequest(
            SshHost: _newSshHost.Trim(),
            Name: string.IsNullOrWhiteSpace(_newName) ? $"{_newSshHost.Trim()}:{targetPort}" : _newName.Trim(),
            IsRemote: string.Equals(_newKind, "remote", StringComparison.OrdinalIgnoreCase),
            BindAddress: string.IsNullOrWhiteSpace(_newBindAddress) ? "127.0.0.1" : _newBindAddress.Trim(),
            ListenPort: listenPort,
            TargetHost: string.IsNullOrWhiteSpace(_newTargetHost) ? "127.0.0.1" : _newTargetHost.Trim(),
            TargetPort: targetPort,
            AutoStart: false,
            AutoReconnect: true,
            StartImmediately: true);
        return CreateTunnelAsync(request);
    }

    protected override Node Build()
    {
        var workspace = Workspace ?? MobileHost.Workspace;
        var host = _selectedHost ?? Host ?? workspace.Hosts.FirstOrDefault(static h => h.IsPaired && h.IsOnline);
        var children = new List<Node>();

        if (!string.IsNullOrWhiteSpace(_errorText))
        {
            children.Add(new Div { Class = "mob-card", Children = [new Text(_errorText) { Class = "mob-pill mob-pill-danger" }] });
        }
        if (!string.IsNullOrWhiteSpace(_statusBanner))
        {
            children.Add(new Div { Class = "mob-card", Children = [new Text(_statusBanner) { Class = "mob-pill mob-pill-success" }] });
        }

        if (host is null)
        {
            children.Add(new Div
            {
                Class = "mob-card",
                Children = [new Text(MobileLangResources.Get(MobileLangResourceKind.TunnelsNoHost)) { Class = "mob-card-muted" }],
            });
        }
        else if (_isLoading && _tunnels.Count == 0 && _sshHosts.Count == 0)
        {
            children.Add(new Div
            {
                Class = "mob-card",
                Children = [new Text(MobileLangResources.Get(MobileLangResourceKind.TunnelsLoading)) { Class = "mob-card-muted" }],
            });
        }
        else
        {
            if (_sshHosts.Count > 0)
            {
                var sshRows = new List<Node>();
                foreach (var ssh in _sshHosts)
                {
                    var captured = ssh;
                    var detail = string.Join(" · ", new[] { captured.User, captured.HostName, captured.Port is { } p ? $":{p}" : null }.Where(static s => !string.IsNullOrWhiteSpace(s)));
                    sshRows.Add(new ListCell
                    {
                        Title = captured.Alias,
                        Subtitle = detail,
                        Icon = ArcIcons.Server,
                        Trailing = new MobileButton
                        {
                            Label = MobileLangResources.Get(MobileLangResourceKind.TunnelsTestHost),
                            Variant = MobileButtonVariant.Tinted,
                            OnClick = ev => { _ = TestSshHostAsync(captured.Alias); },
                        },
                    });
                }

                children.Add(new ListGroup
                {
                    Header = MobileLangResources.Get(MobileLangResourceKind.TunnelsSshHostsHeader),
                    Inset = true,
                    Children = [.. sshRows],
                });
            }

            children.Add(new Text(MobileLangResources.Get(MobileLangResourceKind.TunnelsListHeader)) { Class = "mob-section-title" });
            if (_tunnels.Count == 0)
            {
                children.Add(new Div
                {
                    Class = "mob-card",
                    Children = [new Text(MobileLangResources.Get(MobileLangResourceKind.TunnelsEmpty)) { Class = "mob-card-muted" }],
                });
            }
            else
            {
                foreach (var tunnel in _tunnels)
                {
                    children.Add(BuildTunnelCard(tunnel));
                }
            }
        }

        var createSheet = new Sheet
        {
            Open = _createOpen,
            OpenChanged = open =>
            {
                _createOpen = open;
                if (IsMounted) Invalidate();
            },
            Title = MobileLangResources.Get(MobileLangResourceKind.TunnelsNew),
            ShowGrabber = true,
            Detents = [0.85],
            Children =
            [
                new Div
                {
                    Class = "mob-body",
                    Children =
                    [
                        new Segmented
                        {
                            Value = _newKind,
                            FullWidth = true,
                            ValueChanged = v =>
                            {
                                _newKind = v;
                                if (IsMounted) Invalidate();
                            },
                            Items =
                            [
                                new SegmentedItem("local", MobileLangResources.Get(MobileLangResourceKind.TunnelsKindLocal)),
                                new SegmentedItem("remote", MobileLangResources.Get(MobileLangResourceKind.TunnelsKindRemote)),
                            ],
                        },
                        new TextField
                        {
                            Label = MobileLangResources.Get(MobileLangResourceKind.TunnelsHostAliasLabel),
                            Value = _newSshHost,
                            ValueChanged = v => { _newSshHost = v; if (IsMounted) Invalidate(); },
                        },
                        new TextField
                        {
                            Label = MobileLangResources.Get(MobileLangResourceKind.TunnelsNameLabel),
                            Placeholder = MobileLangResources.Get(MobileLangResourceKind.TunnelsNamePlaceholder),
                            Value = _newName,
                            ValueChanged = v => { _newName = v; if (IsMounted) Invalidate(); },
                        },
                        new TextField
                        {
                            Label = MobileLangResources.Get(MobileLangResourceKind.TunnelsBindLabel),
                            Value = _newBindAddress,
                            ValueChanged = v => { _newBindAddress = v; if (IsMounted) Invalidate(); },
                        },
                        new TextField
                        {
                            Label = MobileLangResources.Get(MobileLangResourceKind.TunnelsListenPortLabel),
                            Value = _newListenPort,
                            ValueChanged = v => { _newListenPort = v; if (IsMounted) Invalidate(); },
                        },
                        new TextField
                        {
                            Label = MobileLangResources.Get(MobileLangResourceKind.TunnelsTargetHostLabel),
                            Value = _newTargetHost,
                            ValueChanged = v => { _newTargetHost = v; if (IsMounted) Invalidate(); },
                        },
                        new TextField
                        {
                            Label = MobileLangResources.Get(MobileLangResourceKind.TunnelsTargetPortLabel),
                            Value = _newTargetPort,
                            ValueChanged = v => { _newTargetPort = v; if (IsMounted) Invalidate(); },
                        },
                        new MobileButton
                        {
                            Label = MobileLangResources.Get(MobileLangResourceKind.TunnelsCreateConfirm),
                            Variant = MobileButtonVariant.Filled,
                            FullWidth = true,
                            Class = "mob-btn-stretch",
                            OnClick = ev => { _ = SubmitNewTunnelAsync(); },
                        },
                    ],
                },
            ],
        };

        var body = new Div { Class = "mob-body", Children = [.. children] };
        body.Attributes["data-testid"] = "tunnels-page-body";

        return new Page
        {
            Title = MobileLangResources.Get(MobileLangResourceKind.TunnelsTitle),
            SafeAreaTop = SafeArea?.Top ?? 0,
            SafeAreaBottom = SafeArea?.Bottom ?? 0,
            Scrollable = true,
            Header = new Navbar
            {
                Title = MobileLangResources.Get(MobileLangResourceKind.TunnelsTitle),
                Subtitle = host?.Name,
                ShowBackButton = true,
                BackLabel = MobileLangResources.Get(MobileLangResourceKind.Back),
                OnBack = () => Navigator?.Back(),
                Trailing = new IconButton
                {
                    Icon = ArcIcons.Plus,
                    Variant = IconButtonVariant.Filled,
                    AriaLabel = MobileLangResources.Get(MobileLangResourceKind.TunnelsNew),
                    OnClick = ev =>
                    {
                        _createOpen = true;
                        if (IsMounted) Invalidate();
                    },
                },
            },
            Overlay = createSheet,
            Children = [body],
        };
    }

    private Node BuildTunnelCard(RemoteTunnel tunnel)
    {
        var captured = tunnel;
        var (stateText, pillClass) = captured.State.ToLowerInvariant() switch
        {
            "running" => (MobileLangResources.Get(MobileLangResourceKind.TunnelsStateRunning), "mob-pill mob-pill-success"),
            "connecting" => (MobileLangResources.Get(MobileLangResourceKind.TunnelsStateConnecting), "mob-pill mob-pill-accent"),
            "reconnecting" => (MobileLangResources.Get(MobileLangResourceKind.TunnelsStateReconnecting), "mob-pill mob-pill-warning"),
            "failed" => (MobileLangResources.Get(MobileLangResourceKind.TunnelsStateFailed), "mob-pill mob-pill-danger"),
            _ => (MobileLangResources.Get(MobileLangResourceKind.TunnelsStateStopped), "mob-pill"),
        };

        var card = new Div
        {
            Class = "mob-card",
            Children =
            [
                new Div
                {
                    Class = "mob-row",
                    Children =
                    [
                        new Div
                        {
                            Class = "mob-col",
                            Children =
                            [
                                new Text(captured.Name) { Class = "mob-card-title" },
                                new Text($"{captured.SshHost} · {captured.EndpointSummary}") { Class = "mob-card-muted" },
                            ],
                        },
                        new Span { Class = pillClass, Children = [new Text(stateText)] },
                    ],
                },
                Hosts.ActivityTabView.BuildTwoColumnActionButtons(
                    leftId: $"tunnel-toggle-{captured.TunnelId}",
                    leftLabel: captured.IsActive
                        ? MobileLangResources.Get(MobileLangResourceKind.TunnelsStop)
                        : MobileLangResources.Get(MobileLangResourceKind.TunnelsStart),
                    leftVariant: captured.IsActive ? MobileButtonVariant.Tinted : MobileButtonVariant.Filled,
                    leftDestructive: false,
                    leftClick: () =>
                    {
                        if (captured.IsActive)
                        {
                            _ = StopTunnelAsync(captured);
                        }
                        else
                        {
                            _ = StartTunnelAsync(captured);
                        }
                    },
                    rightId: $"tunnel-delete-{captured.TunnelId}",
                    rightLabel: MobileLangResources.Get(MobileLangResourceKind.TunnelsDelete),
                    rightVariant: MobileButtonVariant.Tinted,
                    rightDestructive: true,
                    rightClick: () => { _ = DeleteTunnelAsync(captured); }),
            ],
        };
        card.Attributes["data-testid"] = $"tunnel-card-{captured.TunnelId}";
        return card;
    }
}
