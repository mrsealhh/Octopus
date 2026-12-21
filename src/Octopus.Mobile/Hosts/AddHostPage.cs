using AwA.Arc;
using AwA.Arc.Mobile;
using AwAUI.UI;
using Octopus.Mobile.Localization;
using Octopus.Mobile.Platform;
using Octopus.Mobile.Shell;
using Octopus.Mobile.Workspace;
using MobileButton = AwA.Arc.Mobile.Button;
using MobileButtonVariant = AwA.Arc.Mobile.ButtonVariant;

namespace Octopus.Mobile.Hosts;

/// <summary>Add a computer by LAN IP:port, pasted pairing link, or native camera QR scan.</summary>
public sealed class AddHostPage : Component
{
    private string _target = string.Empty;
    private string? _error;

    public string? InitialTarget { get; set; }
    public bool AutoConnect { get; set; }
    public bool AutoScan { get; set; }
    public IRemoteWorkspace? Workspace { get; set; }
    public INavigator? Navigator { get; set; }
    public MobileSafeAreaState? SafeArea { get; set; }

    protected override void OnMount()
    {
        if (!string.IsNullOrWhiteSpace(InitialTarget))
        {
            _target = InitialTarget;
            if (AutoConnect)
            {
                Connect();
            }
        }
        else if (AutoScan && MobileHost.ScanQrCode is not null)
        {
            _ = ScanQrAsync();
        }
        SafeArea?.SafeAreaChanged += OnSafeAreaChanged;
    }

    protected override void OnUnmount()
    {
        SafeArea?.SafeAreaChanged -= OnSafeAreaChanged;
    }

    private void OnSafeAreaChanged(AwAUI.Platform.Thickness _) { if (IsMounted) Invalidate(); }

    protected override Node Build()
    {
        var children = new List<Node>
        {
            new Div
            {
                Class = "mob-card",
                Children =
                [
                    new Text(MobileLangResources.Get(MobileLangResourceKind.AddHostHint)) { Class = "mob-card-muted" },
                    new TextField
                    {
                        Label = MobileLangResources.Get(MobileLangResourceKind.AddHostTarget),
                        Placeholder = "192.168.1.20:7420 or octopus://pair?...",
                        Value = _target,
                        ValueChanged = v =>
                        {
                            _target = v;
                            _error = null;
                            if (IsMounted) Invalidate();
                        },
                        Clearable = true,
                        ErrorText = _error,
                        OnSubmit = _ => Connect(),
                    },
                    new MobileButton
                    {
                        Label = MobileLangResources.Get(MobileLangResourceKind.AddHostConnect),
                        Variant = MobileButtonVariant.Filled,
                        FullWidth = true,
                        Class = "mob-btn-stretch",
                        OnClick = _ => Connect(),
                    },
                ],
            },
            new Div
            {
                Class = "mob-card",
                Children =
                [
                    new Text(MobileLangResources.Get(MobileLangResourceKind.ScanQrToConnect)) { Class = "mob-card-title" },
                    new Text(MobileLangResources.Get(MobileLangResourceKind.ScanQrToConnectHint)) { Class = "mob-card-muted" },
                    new MobileButton
                    {
                        Label = MobileLangResources.Get(MobileLangResourceKind.ScanQrCode),
                        Icon = ArcIcons.Camera,
                        Variant = MobileButtonVariant.Tinted,
                        FullWidth = true,
                        Class = "mob-btn-stretch",
                        OnClick = ev => { _ = ScanQrAsync(); },
                    },
                ],
            },
        };

        return new Page
        {
            Title = MobileLangResources.Get(MobileLangResourceKind.AddHost),
            SafeAreaTop = SafeArea?.Top ?? 0,
            SafeAreaBottom = SafeArea?.Bottom ?? 0,
            Scrollable = true,
            Header = new Navbar
            {
                Title = MobileLangResources.Get(MobileLangResourceKind.AddHost),
                ShowBackButton = true,
                BackLabel = MobileLangResources.Get(MobileLangResourceKind.Back),
                OnBack = () => Navigator?.Back(),
            },
            Children = [new Div { Class = "mob-body", Children = [.. children] }],
        };
    }

    private void Connect()
    {
        if (string.IsNullOrWhiteSpace(_target))
        {
            _error = MobileLangResources.Get(MobileLangResourceKind.AddHostNotAnAddress);
            if (IsMounted) Invalidate();
            return;
        }
        var workspace = Workspace ?? MobileHost.Workspace;
        var attempt = workspace.BeginPairingByTarget(_target);
        Navigator?.ShowPairing(attempt.HostName, attempt);
    }

    private async Task ScanQrAsync()
    {
        if (MobileHost.ScanQrCode is null)
        {
            _error = MobileLangResources.Get(MobileLangResourceKind.ScanQrToConnectHint);
            if (IsMounted) Invalidate();
            return;
        }

        var scanned = await MobileHost.ScanQrCode().ConfigureAwait(false);
        if (!string.IsNullOrWhiteSpace(scanned))
        {
            MobileUiDispatcher.Post(() =>
            {
                if (!IsMounted) return;
                _target = scanned;
                Connect();
            });
        }
    }
}
