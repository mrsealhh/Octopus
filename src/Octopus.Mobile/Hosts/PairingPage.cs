using AwA.Arc.Mobile;
using AwA.Arc.QrCode;
using AwAUI.UI;
using Octopus.Mobile.Localization;
using Octopus.Mobile.Platform;
using Octopus.Mobile.Remote;
using Octopus.Mobile.Shell;
using Octopus.Mobile.Workspace;
using MobileButton = AwA.Arc.Mobile.Button;
using MobileButtonVariant = AwA.Arc.Mobile.ButtonVariant;

namespace Octopus.Mobile.Hosts;

/// <summary>
/// Device pairing verification page displaying the live 6-digit SAS code and native <see cref="QrCode"/>.
/// Subscribes to <see cref="LiveRemoteWorkspace.PairingCodeReceived"/> / <see cref="PairingAttempt.CodeTask"/>
/// and awaits <see cref="PairingAttempt.Completion"/> asynchronously, cancelling the handshake on dismiss.
/// </summary>
public sealed class PairingPage : Component
{
    private string _displayCode = string.Empty;
    private string? _error;
    private bool _completed;
    private bool _cancelled;
    private LiveRemoteWorkspace? _liveWorkspace;

    public required string HostName { get; set; }
    public required PairingAttempt Attempt { get; set; }
    public IRemoteWorkspace? Workspace { get; set; }
    public INavigator? Navigator { get; set; }
    public MobileSafeAreaState? SafeArea { get; set; }

    public string DisplayedCode => _displayCode;
    public string? ErrorMessage => _error;

    protected override void OnMount()
    {
        _displayCode = Attempt.Code;
        _error = null;
        _completed = false;
        _cancelled = false;

        SafeArea?.SafeAreaChanged += OnSafeAreaChanged;

        var workspace = Workspace ?? MobileHost.Workspace;
        if (workspace is LiveRemoteWorkspace live)
        {
            _liveWorkspace = live;
            live.PairingCodeReceived += OnPairingCodeReceived;
        }

        if (Attempt.CodeTask is { } codeTask)
        {
            _ = ObserveCodeAsync(codeTask);
        }

        _ = ObserveCompletionAsync(workspace);
    }

    protected override void OnUnmount()
    {
        SafeArea?.SafeAreaChanged -= OnSafeAreaChanged;
        _liveWorkspace?.PairingCodeReceived -= OnPairingCodeReceived;
        _liveWorkspace = null;

        CancelPendingAttempt();
    }

    private void OnSafeAreaChanged(AwAUI.Platform.Thickness _) { if (IsMounted) Invalidate(); }

    private void OnPairingCodeReceived(string target, string code)
    {
        if (string.IsNullOrWhiteSpace(code)) return;
        if (Attempt.TargetKey is not null && !string.Equals(Attempt.TargetKey, target, StringComparison.Ordinal))
        {
            return;
        }

        MobileUiDispatcher.Post(() =>
        {
            if (!IsMounted || _cancelled) return;
            _displayCode = code;
            Invalidate();
        });
    }

    private async Task ObserveCodeAsync(Task<string> codeTask)
    {
        try
        {
            var code = await codeTask.ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(code)) return;

            MobileUiDispatcher.Post(() =>
            {
                if (!IsMounted || _cancelled) return;
                _displayCode = code;
                Invalidate();
            });
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException)
        {
        }
    }

    private async Task ObserveCompletionAsync(IRemoteWorkspace workspace)
    {
        bool paired;
        string? error = null;
        try
        {
            paired = await Attempt.Completion.ConfigureAwait(false);
            if (!paired)
            {
                error = Attempt.ErrorMessage ?? MobileLangResources.Get(MobileLangResourceKind.PairingFailed);
            }
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or TimeoutException)
        {
            paired = false;
            error = ex.Message;
        }

        MobileUiDispatcher.Post(() =>
        {
            if (_cancelled || !IsMounted) return;
            _completed = true;

            if (paired)
            {
                var pairedHost = FindPairedHost(workspace);
                Navigator?.Back();
                if (pairedHost is not null)
                {
                    Navigator?.ShowHost(pairedHost);
                }
                return;
            }

            _error = error ?? MobileLangResources.Get(MobileLangResourceKind.PairingFailed);
            Invalidate();
        });
    }

    private RemoteHost? FindPairedHost(IRemoteWorkspace workspace)
    {
        if (!string.IsNullOrWhiteSpace(Attempt.HostId))
        {
            var byId = workspace.Hosts.FirstOrDefault(h => string.Equals(h.Id, Attempt.HostId, StringComparison.Ordinal));
            if (byId is not null) return byId;
        }

        var byName = workspace.Hosts.FirstOrDefault(h =>
            h.IsPaired && string.Equals(h.Name, HostName, StringComparison.OrdinalIgnoreCase));
        return byName ?? workspace.Hosts.FirstOrDefault(static h => h.IsPaired);
    }

    public void CancelPairing()
    {
        CancelPendingAttempt();
        Navigator?.Back();
    }

    private void CancelPendingAttempt()
    {
        if (_completed || _cancelled) return;
        _cancelled = true;
        Attempt.Cancel();
    }

    protected override Node Build()
    {
        var qr = new QrCode
        {
            Value = Attempt.PairingUri,
            Size = 180f,
            Status = QrCodeStatus.Active,
            Variant = QrCodeVariant.Bordered,
            AccessibleLabel = MobileLangResources.Get(MobileLangResourceKind.PairingTitle),
        };

        var codeNode = new Text(_displayCode)
        {
            Style = "font-size: 32px; font-weight: 700; font-family: var(--arc-font-mono); letter-spacing: 4px;",
        };
        codeNode.Attributes["data-testid"] = "pairing-code-text";

        var cardChildren = new List<Node>
        {
            new Text(MobileLangResources.Get(MobileLangResourceKind.PairingHint)) { Class = "mob-card-muted" },
            codeNode,
            qr,
        };

        if (!string.IsNullOrWhiteSpace(_error))
        {
            var errNode = new Text(_error) { Class = "mob-pill mob-pill-danger" };
            errNode.Attributes["data-testid"] = "pairing-error-text";
            cardChildren.Add(errNode);
        }
        else
        {
            var waitingLabel = string.Equals(_displayCode, "------", StringComparison.Ordinal)
                ? MobileLangResources.Get(MobileLangResourceKind.PairingContacting)
                : MobileLangResources.Get(MobileLangResourceKind.PairingWaiting);
            cardChildren.Add(new Text(waitingLabel) { Class = "mob-card-muted" });
        }

        cardChildren.Add(new MobileButton
        {
            Label = MobileLangResources.Get(MobileLangResourceKind.Cancel),
            Variant = MobileButtonVariant.Tinted,
            FullWidth = true,
            Class = "mob-btn-stretch",
            OnClick = _ => CancelPairing(),
        });

        return new Page
        {
            Title = MobileLangResources.Get(MobileLangResourceKind.PairingTitle),
            SafeAreaTop = SafeArea?.Top ?? 0,
            SafeAreaBottom = SafeArea?.Bottom ?? 0,
            Scrollable = true,
            Header = new Navbar
            {
                Title = MobileLangResources.Get(MobileLangResourceKind.PairingTitle),
                Subtitle = HostName,
                ShowBackButton = true,
                BackLabel = MobileLangResources.Get(MobileLangResourceKind.Back),
                OnBack = CancelPairing,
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
                            Style = "align-items: center;",
                            Children = [.. cardChildren],
                        },
                    ],
                },
            ],
        };
    }
}
