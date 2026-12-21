using AwA.Arc.Mobile;
using AwAUI.UI;
using Octopus.Mobile.Localization;
using Octopus.Mobile.Platform;
using Octopus.Mobile.Shell;
using Octopus.Mobile.Workspace;
using Octopus.Remote.Relay;
using MobileButton = AwA.Arc.Mobile.Button;
using MobileButtonVariant = AwA.Arc.Mobile.ButtonVariant;

namespace Octopus.Mobile.Hosts;

/// <summary>Self-hosted Octopus relay server setup page supporting both browser login and direct Access Key sign-in.</summary>
public sealed class CustomServerPage : Component
{
    private string _serverUrl = "https://octoterm.si";
    private bool _serverUrlExplicitlySet;
    private string _accessKey = string.Empty;
    private bool _submitting;
    private string? _error;
    private CancellationTokenSource? _submitCts;

    public string? InitialLink { get; set; }
    public IAccountSession? Account { get; set; }
    public INavigator? Navigator { get; set; }
    public MobileSafeAreaState? SafeArea { get; set; }

    public string ServerUrl
    {
        get => _serverUrl;
        set
        {
            _serverUrl = value ?? string.Empty;
            _serverUrlExplicitlySet = true;
            _error = null;
            if (IsMounted) Invalidate();
        }
    }

    public string AccessKey
    {
        get => _accessKey;
        set
        {
            _accessKey = value ?? string.Empty;
            _error = null;
            if (IsMounted) Invalidate();
        }
    }

    public string? ErrorMessage => _error;
    public bool IsSubmitting => _submitting;

    protected override void OnMount()
    {
        if (!string.IsNullOrWhiteSpace(InitialLink))
        {
            _serverUrl = InitialLink;
        }
        else if (!_serverUrlExplicitlySet && Account?.Server is { Length: > 0 } existing)
        {
            _serverUrl = existing;
        }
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

    public async Task SubmitAsync(CancellationToken cancellationToken = default)
    {
        if (_submitting) return;

        var server = _serverUrl.Trim();
        if (string.IsNullOrWhiteSpace(server))
        {
            _error = MobileLangResources.Get(MobileLangResourceKind.SignInFailed);
            if (IsMounted) Invalidate();
            return;
        }

        CancelSubmit();
        var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        _submitCts = cts;
        var ct = cts.Token;

        _submitting = true;
        _error = null;
        if (IsMounted) Invalidate();

        try
        {
            var account = Account ?? MobileHost.Account;
            var key = _accessKey.Trim();
            if (!string.IsNullOrEmpty(key))
            {
                await account.SignInWithKeyAsync(server, key, ct).ConfigureAwait(false);
            }
            else
            {
                await account.SignInAsync(server, ct).ConfigureAwait(false);
            }

            if (ct.IsCancellationRequested) return;
            MobileUiDispatcher.Post(() =>
            {
                _submitting = false;
                if (IsMounted) Invalidate();
                Navigator?.ShowFirst();
            });
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            MobileUiDispatcher.Post(() =>
            {
                _submitting = false;
                if (IsMounted) Invalidate();
            });
        }
        catch (Exception ex) when (ex is IOException or RelayException or InvalidOperationException or TimeoutException)
        {
            MobileUiDispatcher.Post(() =>
            {
                _submitting = false;
                _error = ex.Message;
                if (IsMounted) Invalidate();
            });
        }
    }

    protected override Node Build()
    {
        var cardChildren = new List<Node>
        {
            new Text(MobileLangResources.Get(MobileLangResourceKind.SignInServerHint)) { Class = "mob-card-muted" },
            new TextField
            {
                Label = MobileLangResources.Get(MobileLangResourceKind.SignInServer),
                Value = _serverUrl,
                ValueChanged = v =>
                {
                    _serverUrl = v;
                    _error = null;
                    if (IsMounted) Invalidate();
                },
                Disabled = _submitting,
                Clearable = true,
            },
            new TextField
            {
                Label = MobileLangResources.Get(MobileLangResourceKind.SignInAccessKey),
                Placeholder = MobileLangResources.Get(MobileLangResourceKind.SignInAccessKeyPlaceholder),
                Value = _accessKey,
                ValueChanged = v =>
                {
                    _accessKey = v;
                    _error = null;
                    if (IsMounted) Invalidate();
                },
                Disabled = _submitting,
                OnSubmit = ev => _ = SubmitAsync(),
            },
        };

        if (!string.IsNullOrWhiteSpace(_error))
        {
            cardChildren.Add(new Text(_error) { Class = "mob-pill mob-pill-danger" });
        }

        cardChildren.Add(new MobileButton
        {
            Label = _submitting
                ? MobileLangResources.Get(MobileLangResourceKind.SignInStarting)
                : MobileLangResources.Get(MobileLangResourceKind.SignInStart),
            Variant = MobileButtonVariant.Filled,
            FullWidth = true,
            Disabled = _submitting,
            IsLoading = _submitting,
            Class = "mob-btn-stretch",
            OnClick = ev => _ = SubmitAsync(),
        });

        return new Page
        {
            Title = MobileLangResources.Get(MobileLangResourceKind.SignInServer),
            SafeAreaTop = SafeArea?.Top ?? 0,
            SafeAreaBottom = SafeArea?.Bottom ?? 0,
            Scrollable = true,
            Header = new Navbar
            {
                Title = MobileLangResources.Get(MobileLangResourceKind.SignInServer),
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
                            Children = [.. cardChildren],
                        },
                    ],
                },
            ],
        };
    }
}
