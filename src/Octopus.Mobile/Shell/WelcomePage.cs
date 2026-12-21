using AwA.Arc;
using AwA.Arc.Mobile;
using AwAUI.UI;
using Octopus.Mobile.Common;
using Octopus.Mobile.Localization;
using Octopus.Mobile.Platform;
using Octopus.Mobile.Workspace;
using Octopus.Remote.Relay;
using MobileButton = AwA.Arc.Mobile.Button;
using MobileButtonVariant = AwA.Arc.Mobile.ButtonVariant;

namespace Octopus.Mobile.Shell;

/// <summary>First-run / signed-out Welcome &amp; Pairing entry page with device-code browser sign-in status.</summary>
public sealed class WelcomePage : Component
{
    private bool _signingIn;
    private string? _error;

    public IAccountSession? Account { get; set; }
    public INavigator? Navigator { get; set; }
    public MobileSafeAreaState? SafeArea { get; set; }

    protected override void OnMount()
    {
        var account = Account ?? MobileHost.Account;
        account.Changed += OnAccountChanged;
        SafeArea?.SafeAreaChanged += OnSafeAreaChanged;
        MobileLangResources.LanguageChanged += OnLanguageChanged;
    }

    protected override void OnUnmount()
    {
        var account = Account ?? MobileHost.Account;
        account.Changed -= OnAccountChanged;
        SafeArea?.SafeAreaChanged -= OnSafeAreaChanged;
        MobileLangResources.LanguageChanged -= OnLanguageChanged;
    }

    private void OnAccountChanged() => MobileUiDispatcher.Post(() => { if (IsMounted) Invalidate(); });
    private void OnSafeAreaChanged(AwAUI.Platform.Thickness _) { if (IsMounted) Invalidate(); }
    private void OnLanguageChanged(object? sender, string language) { if (IsMounted) Invalidate(); }

    private async Task StartSignInAsync(IAccountSession account)
    {
        if (_signingIn || account.IsSigningIn) return;
        _signingIn = true;
        _error = null;
        if (IsMounted) Invalidate();

        try
        {
            await account.SignInAsync().ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex) when (ex is IOException or RelayException or InvalidOperationException or TimeoutException)
        {
            MobileUiDispatcher.Post(() =>
            {
                _error = ex.Message;
                if (IsMounted) Invalidate();
            });
        }
        finally
        {
            MobileUiDispatcher.Post(() =>
            {
                _signingIn = false;
                if (IsMounted) Invalidate();
            });
        }
    }

    protected override Node Build()
    {
        var account = Account ?? MobileHost.Account;
        var isBusy = _signingIn || account.IsSigningIn;
        var pendingCode = account.PendingSignInCode;
        var pendingUri = account.PendingSignInUri;

        var actions = new List<Node>
        {
            new MobileButton
            {
                Label = isBusy
                    ? MobileLangResources.Get(MobileLangResourceKind.SignInStarting)
                    : MobileLangResources.Get(MobileLangResourceKind.SignInWithOfficial),
                Icon = ArcIcons.Globe,
                Variant = MobileButtonVariant.Filled,
                FullWidth = true,
                Disabled = isBusy,
                IsLoading = isBusy,
                Class = "mob-btn-stretch",
                OnClick = ev => _ = StartSignInAsync(account),
            },
            new MobileButton
            {
                Label = MobileLangResources.Get(MobileLangResourceKind.ScanQrToConnect),
                Icon = ArcIcons.Camera,
                Variant = MobileButtonVariant.Tinted,
                FullWidth = true,
                Class = "mob-btn-stretch",
                OnClick = _ => Navigator?.ShowAddHost(),
            },
            new MobileButton
            {
                Label = MobileLangResources.Get(MobileLangResourceKind.UseLocal),
                Variant = MobileButtonVariant.Plain,
                FullWidth = true,
                Class = "mob-btn-stretch",
                OnClick = _ => account.UseLocalOnly(),
            },
            new MobileButton
            {
                Label = MobileLangResources.Get(MobileLangResourceKind.SignInServer),
                Variant = MobileButtonVariant.Plain,
                FullWidth = true,
                Class = "mob-btn-stretch",
                OnClick = _ => Navigator?.ShowCustomServer(),
            },
        };

        var bodyChildren = new List<Node>
        {
            new Div
            {
                Class = "mob-card",
                Style = "align-items: center; text-align: center;",
                Children =
                [
                    MobileAssets.BuildAgentBadge("agy", "Octopus", "#2563EB", 56),
                    new Text("Octopus") { Style = "font-size: 24px; font-weight: 700;" },
                    new Text(MobileLangResources.Get(MobileLangResourceKind.WelcomeTagline)) { Class = "mob-card-muted" },
                ],
            },
        };

        if (!string.IsNullOrWhiteSpace(pendingCode) || pendingUri is not null)
        {
            var verifyItems = new List<Node>
            {
                new Text(MobileLangResources.Get(MobileLangResourceKind.SignInWaiting)) { Class = "mob-card-muted" },
            };
            if (!string.IsNullOrWhiteSpace(pendingCode))
            {
                var codeText = new Text(pendingCode)
                {
                    Style = "font-size: 26px; font-weight: 700; font-family: var(--arc-font-mono); letter-spacing: 3px;",
                };
                codeText.Attributes["data-testid"] = "welcome-signin-code";
                verifyItems.Add(codeText);
            }
            if (pendingUri is not null)
            {
                verifyItems.Add(new MobileButton
                {
                    Label = MobileLangResources.Get(MobileLangResourceKind.SignInOpenBrowser),
                    Icon = ArcIcons.Globe,
                    Variant = MobileButtonVariant.Tinted,
                    FullWidth = true,
                    Class = "mob-btn-stretch",
                    OnClick = _ => MobileHost.OpenBrowser(pendingUri),
                });
            }

            bodyChildren.Add(new Div
            {
                Class = "mob-card",
                Style = "align-items: center; text-align: center;",
                Children = [.. verifyItems],
            });
        }

        var errorText = _error ?? account.LastSignInError;
        if (!string.IsNullOrWhiteSpace(errorText))
        {
            bodyChildren.Add(new Div
            {
                Class = "mob-card",
                Children = [new Text(errorText) { Class = "mob-pill mob-pill-danger" }],
            });
        }

        bodyChildren.Add(new Div { Class = "mob-card", Children = [.. actions] });

        return new Page
        {
            Title = "Octopus",
            SafeAreaTop = SafeArea?.Top ?? 0,
            SafeAreaBottom = SafeArea?.Bottom ?? 0,
            Scrollable = true,
            Children =
            [
                new Div
                {
                    Class = "mob-body",
                    Style = "justify-content: center; padding-top: 40px;",
                    Children = [.. bodyChildren],
                },
            ],
        };
    }
}
