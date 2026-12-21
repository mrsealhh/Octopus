using AwA.Arc.Mobile;
using AwAUI.UI;
using Octopus.Mobile.Localization;
using Octopus.Mobile.Platform;
using Octopus.Mobile.Shell;
using Octopus.Mobile.Workspace;
using MobileButton = AwA.Arc.Mobile.Button;
using MobileButtonVariant = AwA.Arc.Mobile.ButtonVariant;

namespace Octopus.Mobile.Hosts;

/// <summary>Access-password unlock page for pairing with an account computer without scanning a QR code.</summary>
public sealed class AccessPasswordPage : Component
{
    private string _password = string.Empty;
    private string? _error;
    private bool _submitting;
    private CancellationTokenSource? _submitCts;

    public required RemoteHost Host { get; set; }
    public IRemoteWorkspace? Workspace { get; set; }
    public INavigator? Navigator { get; set; }
    public MobileSafeAreaState? SafeArea { get; set; }

    protected override void OnMount()
    {
        SafeArea?.SafeAreaChanged += OnSafeAreaChanged;
    }

    protected override void OnUnmount()
    {
        SafeArea?.SafeAreaChanged -= OnSafeAreaChanged;
        CancelSubmit();
    }

    private void OnSafeAreaChanged(AwAUI.Platform.Thickness _) { if (IsMounted) Invalidate(); }

    private void CancelSubmit()
    {
        var cts = Interlocked.Exchange(ref _submitCts, null);
        if (cts is not null)
        {
            try
            {
                cts.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }
            cts.Dispose();
        }
    }

    protected override Node Build() =>
        new Page
        {
            Title = Host.Name,
            SafeAreaTop = SafeArea?.Top ?? 0,
            SafeAreaBottom = SafeArea?.Bottom ?? 0,
            Scrollable = true,
            Header = new Navbar
            {
                Title = Host.Name,
                Subtitle = MobileLangResources.Get(MobileLangResourceKind.AccessPasswordAction),
                ShowBackButton = true,
                BackLabel = MobileLangResources.Get(MobileLangResourceKind.Back),
                OnBack = () => Navigator?.Back(),
            },
            Children =
            [
                new Div
                {
                    Class = "mob-body",
                    Children =
                    [
                        new Div
                        {
                            Class = "mob-card",
                            Children =
                            [
                                new Text(MobileLangResources.Get(MobileLangResourceKind.AccessPasswordIntro)) { Class = "mob-card-muted" },
                                new TextField
                                {
                                    Label = MobileLangResources.Get(MobileLangResourceKind.AccessPasswordLabel),
                                    Placeholder = MobileLangResources.Get(MobileLangResourceKind.AccessPasswordHint),
                                    Value = _password,
                                    ValueChanged = v =>
                                    {
                                        _password = v;
                                        _error = null;
                                        if (IsMounted) Invalidate();
                                    },
                                    ErrorText = _error,
                                    Disabled = _submitting,
                                    OnSubmit = ev => _ = SubmitAsync(),
                                },
                                new MobileButton
                                {
                                    Label = MobileLangResources.Get(MobileLangResourceKind.AccessPasswordSubmit),
                                    Variant = MobileButtonVariant.Filled,
                                    FullWidth = true,
                                    Disabled = _submitting,
                                    IsLoading = _submitting,
                                    Class = "mob-btn-stretch",
                                    OnClick = ev => _ = SubmitAsync(),
                                },
                                new MobileButton
                                {
                                    Label = MobileLangResources.Get(MobileLangResourceKind.AccessPasswordUsePairing),
                                    Variant = MobileButtonVariant.Plain,
                                    FullWidth = true,
                                    Disabled = _submitting,
                                    Class = "mob-btn-stretch",
                                    OnClick = _ => Navigator?.ShowPairing(Host),
                                },
                            ],
                        },
                    ],
                },
            ],
        };

    private async Task SubmitAsync()
    {
        if (_submitting) return;

        CancelSubmit();
        var cts = new CancellationTokenSource();
        _submitCts = cts;
        var ct = cts.Token;

        _submitting = true;
        _error = null;
        if (IsMounted) Invalidate();

        try
        {
            var workspace = Workspace ?? MobileHost.Workspace;
            var outcome = await workspace.AccessWithPasswordAsync(Host, _password, ct).ConfigureAwait(false);
            if (ct.IsCancellationRequested) return;

            MobileUiDispatcher.Post(() =>
            {
                if (!IsMounted || ct.IsCancellationRequested) return;
                _submitting = false;
                if (outcome == AccessOutcome.Succeeded)
                {
                    Navigator?.Back();
                    Navigator?.ShowHost(Host);
                    return;
                }

                _error = outcome switch
                {
                    AccessOutcome.NotAPassword => MobileLangResources.Get(MobileLangResourceKind.AccessPasswordInvalid),
                    AccessOutcome.HostOffline => MobileLangResources.Get(MobileLangResourceKind.AccessPasswordUnreachable),
                    _ => MobileLangResources.Get(MobileLangResourceKind.AccessPasswordWrong),
                };
                Invalidate();
            });
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or TimeoutException)
        {
            MobileUiDispatcher.Post(() =>
            {
                if (!IsMounted || ct.IsCancellationRequested) return;
                _submitting = false;
                _error = ex.Message;
                Invalidate();
            });
        }
    }
}
