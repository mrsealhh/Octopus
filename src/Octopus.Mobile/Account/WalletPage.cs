using System.Globalization;
using AwA.Arc;
using AwA.Arc.Mobile;
using AwAUI.UI;
using Octopus.Mobile.Localization;
using Octopus.Mobile.Platform;
using Octopus.Mobile.Shell;
using Octopus.Mobile.Workspace;
using Octopus.Remote.Relay;
using MobileButton = AwA.Arc.Mobile.Button;
using MobileButtonVariant = AwA.Arc.Mobile.ButtonVariant;

namespace Octopus.Mobile.Account;

/// <summary>
/// Mobile CoWork Wallet page wired to <see cref="IAccountSession"/> / <see cref="RelayCoWorkClient"/>:
/// live balance breakdown, billing Team switcher, currency selector, recharge preset tiers,
/// Stripe Checkout launch via <see cref="MobileHost.OpenBrowser"/>, and order status polling on refresh
/// (strictly read-only on iOS when <see cref="MobileHost.SupportsExternalTopUp"/> is false).
/// </summary>
public sealed class WalletPage : Component
{
    private CoWorkIntegrationStatus? _status;
    private CoWorkTeamsInfo? _teams;
    private CoWorkRechargeOptionsInfo? _rechargeOptions;
    private CoWorkRechargeCheckoutInfo? _activeCheckout;
    private CoWorkRechargeOrderInfo? _activeOrder;
    private string _selectedPayCurrency = "USD";
    private decimal _selectedAmount;
    private bool _isLoading;
    private bool _isCheckingOut;
    private string? _errorText;
    private string? _noticeText;

    public IAccountSession? Account { get; set; }
    public INavigator? Navigator { get; set; }
    public MobileSafeAreaState? SafeArea { get; set; }

    public CoWorkIntegrationStatus? Status => _status;
    public CoWorkTeamsInfo? Teams => _teams;
    public CoWorkRechargeOptionsInfo? RechargeOptions => _rechargeOptions;
    public CoWorkRechargeOrderInfo? ActiveOrder => _activeOrder;
    public string SelectedPayCurrency => _selectedPayCurrency;
    public decimal SelectedAmount => _selectedAmount;
    public string? ErrorText => _errorText;
    public string? NoticeText => _noticeText;

    protected override void OnMount()
    {
        var account = Account ?? MobileHost.Account;
        _status = account.CachedCoWorkStatus;
        SafeArea?.SafeAreaChanged += OnSafeAreaChanged;
        MobileHost.Foregrounded += OnForegrounded;
        _ = RefreshAsync();
    }

    protected override void OnUnmount()
    {
        SafeArea?.SafeAreaChanged -= OnSafeAreaChanged;
        MobileHost.Foregrounded -= OnForegrounded;
    }

    private void OnSafeAreaChanged(AwAUI.Platform.Thickness _) { if (IsMounted) Invalidate(); }

    private void OnForegrounded()
    {
        if (!string.IsNullOrWhiteSpace(ActiveOrderNo) && !(_activeOrder?.IsTerminal ?? false))
        {
            _ = CheckOrderStatusAsync();
        }
        else
        {
            _ = RefreshAsync();
        }
    }

    private string ActiveOrderNo => _activeOrder?.OrderNo ?? _activeCheckout?.OrderNo ?? string.Empty;

    public async Task RefreshAsync(CancellationToken cancellationToken = default)
    {
        if (_isLoading) return;
        var account = Account ?? MobileHost.Account;
        _isLoading = true;
        _errorText = null;
        if (IsMounted) Invalidate();

        try
        {
            if (!string.IsNullOrWhiteSpace(ActiveOrderNo) && !(_activeOrder?.IsTerminal ?? false))
            {
                var orderResult = await account.GetCoWorkRechargeOrderAsync(ActiveOrderNo, cancellationToken).ConfigureAwait(false);
                if (orderResult.Succeeded && orderResult.Order is { } polled)
                {
                    _activeOrder = polled;
                    if (polled.IsSettled)
                    {
                        var credited = FormatMoney(polled.Currency, polled.ActualAmount > 0m ? polled.ActualAmount : polled.Amount);
                        _noticeText = MobileLangResources.Format(MobileLangResourceKind.WalletPaymentReceivedFormat, [credited]);
                    }
                }
            }

            var status = await account.GetCoWorkStatusAsync(cancellationToken).ConfigureAwait(false);
            CoWorkTeamsInfo? teams = null;
            CoWorkRechargeOptionsResult? options = null;

            if (status is { Bound: true, Status: "active" })
            {
                teams = await account.GetCoWorkTeamsAsync(cancellationToken).ConfigureAwait(false);
                if (MobileHost.SupportsExternalTopUp)
                {
                    options = await account.GetCoWorkRechargeOptionsAsync(cancellationToken).ConfigureAwait(false);
                }
            }

            MobileUiDispatcher.Post(() =>
            {
                _status = status;
                _teams = teams;
                ApplyRechargeOptions(options);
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

    public async Task SelectTeamAsync(string teamId, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(teamId) || _isLoading) return;
        var account = Account ?? MobileHost.Account;
        _errorText = null;
        var result = await account.SelectCoWorkTeamAsync(teamId, cancellationToken).ConfigureAwait(false);
        if (!result.Succeeded)
        {
            MobileUiDispatcher.Post(() =>
            {
                _errorText = result.Error ?? MobileLangResources.Get(MobileLangResourceKind.WalletErrorGeneric);
                if (IsMounted) Invalidate();
            });
            return;
        }

        await RefreshAsync(cancellationToken).ConfigureAwait(false);
    }

    public void SelectCurrency(string currencyCode)
    {
        if (string.IsNullOrWhiteSpace(currencyCode)) return;
        _selectedPayCurrency = currencyCode.Trim().ToUpperInvariant();
        if (IsMounted) Invalidate();
    }

    public void SelectAmount(decimal amount)
    {
        if (amount <= 0m) return;
        _selectedAmount = amount;
        if (IsMounted) Invalidate();
    }

    public async Task StartRechargeAsync(CancellationToken cancellationToken = default)
    {
        if (!MobileHost.SupportsExternalTopUp || _isCheckingOut || _selectedAmount <= 0m) return;
        var account = Account ?? MobileHost.Account;
        _isCheckingOut = true;
        _errorText = null;
        _noticeText = null;
        if (IsMounted) Invalidate();

        try
        {
            var baseCurrency = _rechargeOptions?.Currency ?? _status?.Wallet?.Currency ?? "USD";
            var requestCurrency = string.Equals(_selectedPayCurrency, baseCurrency, StringComparison.OrdinalIgnoreCase)
                ? null
                : _selectedPayCurrency;
            var res = await account.CreateCoWorkRechargeCheckoutAsync(_selectedAmount, requestCurrency, cancellationToken).ConfigureAwait(false);
            if (!res.Succeeded || res.Checkout is null)
            {
                MobileUiDispatcher.Post(() =>
                {
                    _errorText = res.Detail ?? res.Error ?? MobileLangResources.Get(MobileLangResourceKind.WalletErrorGeneric);
                    _isCheckingOut = false;
                    if (IsMounted) Invalidate();
                });
                return;
            }

            var checkout = res.Checkout;
            MobileUiDispatcher.Post(() =>
            {
                _activeCheckout = checkout;
                _activeOrder = new CoWorkRechargeOrderInfo(
                    checkout.OrderNo,
                    "Pending",
                    checkout.Amount,
                    checkout.Amount,
                    0m,
                    checkout.Currency,
                    checkout.PayCurrency,
                    checkout.PayAmount,
                    null,
                    null,
                    checkout.ExpiresAt);
                _noticeText = MobileLangResources.Get(MobileLangResourceKind.WalletCheckoutOpened);
                _isCheckingOut = false;
                if (IsMounted) Invalidate();
            });

            if (Uri.TryCreate(checkout.CheckoutUrl, UriKind.Absolute, out var uri))
            {
                MobileHost.OpenBrowser?.Invoke(uri);
            }
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or TimeoutException)
        {
            MobileUiDispatcher.Post(() =>
            {
                _errorText = ex.Message;
                _isCheckingOut = false;
                if (IsMounted) Invalidate();
            });
        }
    }

    public async Task CheckOrderStatusAsync(CancellationToken cancellationToken = default)
    {
        var orderNo = ActiveOrderNo;
        if (string.IsNullOrWhiteSpace(orderNo)) return;

        var account = Account ?? MobileHost.Account;
        var res = await account.GetCoWorkRechargeOrderAsync(orderNo, cancellationToken).ConfigureAwait(false);
        if (!res.Succeeded || res.Order is null)
        {
            MobileUiDispatcher.Post(() =>
            {
                _errorText = res.Detail ?? res.Error ?? MobileLangResources.Get(MobileLangResourceKind.WalletErrorGeneric);
                if (IsMounted) Invalidate();
            });
            return;
        }

        var order = res.Order;
        CoWorkIntegrationStatus? refreshedStatus = null;
        if (order.IsSettled)
        {
            refreshedStatus = await account.GetCoWorkStatusAsync(cancellationToken).ConfigureAwait(false);
        }

        MobileUiDispatcher.Post(() =>
        {
            _activeOrder = order;
            if (refreshedStatus is not null)
            {
                _status = refreshedStatus;
            }
            if (order.IsSettled)
            {
                var credited = FormatMoney(order.Currency, order.ActualAmount > 0m ? order.ActualAmount : order.Amount);
                _noticeText = MobileLangResources.Format(MobileLangResourceKind.WalletPaymentReceivedFormat, [credited]);
            }
            if (IsMounted) Invalidate();
        });
    }

    private void ApplyRechargeOptions(CoWorkRechargeOptionsResult? result)
    {
        if (result is null || !result.Succeeded || result.Options is null)
        {
            _rechargeOptions = null;
            return;
        }

        _rechargeOptions = result.Options;
        var baseCurrency = string.IsNullOrWhiteSpace(result.Options.Currency) ? "USD" : result.Options.Currency.Trim().ToUpperInvariant();
        var validCurrencies = BuildCurrencyList(result.Options);
        if (!validCurrencies.Any(c => string.Equals(c.Code, _selectedPayCurrency, StringComparison.OrdinalIgnoreCase)))
        {
            _selectedPayCurrency = baseCurrency;
        }

        if (result.Options.Amounts.Count > 0 && !result.Options.Amounts.Contains(_selectedAmount))
        {
            _selectedAmount = result.Options.Amounts.Contains(20m) ? 20m : result.Options.Amounts[0];
        }
    }

    protected override Node Build()
    {
        var account = Account ?? MobileHost.Account;
        var children = new List<Node>();

        if (!string.IsNullOrWhiteSpace(_errorText))
        {
            children.Add(new Div
            {
                Class = "mob-card",
                Children = [new Text(_errorText) { Class = "mob-pill mob-pill-danger" }],
            });
        }

        if (!string.IsNullOrWhiteSpace(_noticeText))
        {
            var notice = new Div
            {
                Class = "mob-card",
                Children = [new Text(_noticeText) { Class = "mob-pill mob-pill-success" }],
            };
            notice.Attributes["data-testid"] = "wallet-notice";
            children.Add(notice);
        }

        // Balance summary & breakdown card
        var wallet = _status?.Wallet;
        var availableText = wallet is not null
            ? FormatBalance(wallet.Currency, wallet.AvailableBalance)
            : account.WalletBalanceText;
        var statusBadgeText = _status is { Bound: true, Status: "active" }
            ? MobileLangResources.Get(MobileLangResourceKind.WalletStatusConnected)
            : _status is { Bound: true }
                ? MobileLangResources.Get(MobileLangResourceKind.WalletStatusReauth)
                : MobileLangResources.Get(MobileLangResourceKind.WalletStatusUnbound);
        var statusBadgeClass = _status is { Bound: true, Status: "active" }
            ? "mob-pill mob-pill-success"
            : _status is { Bound: true }
                ? "mob-pill mob-pill-warning"
                : "mob-pill";

        var balanceChildren = new List<Node>
        {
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
                            new Text(MobileLangResources.Get(MobileLangResourceKind.WalletAvailableBalance)) { Class = "mob-card-muted" },
                            new Text(availableText) { Style = "font-size: 32px; font-weight: 700;" },
                        ],
                    },
                    new Span { Class = statusBadgeClass, Children = [new Text(statusBadgeText)] },
                ],
            },
        };

        if (!string.IsNullOrWhiteSpace(_status?.CoWorkEmail) || !string.IsNullOrWhiteSpace(_status?.SelectedTeamName))
        {
            var identityParts = new List<string>();
            if (!string.IsNullOrWhiteSpace(_status.CoWorkDisplayName)) identityParts.Add(_status.CoWorkDisplayName);
            if (!string.IsNullOrWhiteSpace(_status.CoWorkEmail)) identityParts.Add(_status.CoWorkEmail);
            if (!string.IsNullOrWhiteSpace(_status.SelectedTeamName)) identityParts.Add(_status.SelectedTeamName);
            balanceChildren.Add(new Text(string.Join(" · ", identityParts)) { Class = "mob-card-muted" });
        }

        if (wallet is not null)
        {
            var breakdownGrid = new Div
            {
                Class = "mob-grid-2col",
                Children =
                [
                    BuildStatTile(MobileLangResources.Get(MobileLangResourceKind.WalletCashBalance), FormatBalance(wallet.Currency, wallet.CashBalance)),
                    BuildStatTile(MobileLangResources.Get(MobileLangResourceKind.WalletGiftBalance), FormatBalance(wallet.Currency, wallet.GiftBalance)),
                    BuildStatTile(MobileLangResources.Get(MobileLangResourceKind.WalletFrozenAmount), FormatBalance(wallet.Currency, wallet.FrozenAmount)),
                    BuildStatTile(MobileLangResources.Get(MobileLangResourceKind.WalletTotalConsumed), FormatBalance(wallet.Currency, wallet.TotalConsumed)),
                ],
            };
            breakdownGrid.Attributes["data-testid"] = "wallet-breakdown";
            balanceChildren.Add(breakdownGrid);
        }

        var balanceCard = new Div { Class = "mob-card", Children = [.. balanceChildren] };
        balanceCard.Attributes["data-testid"] = "wallet-balance-card";
        children.Add(balanceCard);

        // Team switcher card
        if (_teams is { Teams.Count: > 1 })
        {
            var teamChips = new List<Node>();
            foreach (var team in _teams.Teams)
            {
                var captured = team;
                var selected = captured.IsSelected
                    || string.Equals(captured.Id, _status?.SelectedTeamId ?? _teams.SelectedTeamId, StringComparison.OrdinalIgnoreCase);
                var btn = new MobileButton
                {
                    Label = string.IsNullOrWhiteSpace(captured.Role) ? captured.Name : $"{captured.Name} · {captured.Role}",
                    Variant = selected ? MobileButtonVariant.Filled : MobileButtonVariant.Tinted,
                    OnClick = ev => { _ = SelectTeamAsync(captured.Id); },
                };
                var btnWrap = new Div { Children = [btn] };
                btnWrap.Attributes["data-testid"] = $"wallet-team-{captured.Id}";
                teamChips.Add(btnWrap);
            }

            var teamCard = new Div
            {
                Class = "mob-card",
                Children =
                [
                    new Text(MobileLangResources.Get(MobileLangResourceKind.WalletBillingTeam)) { Class = "mob-card-title" },
                    new Div { Class = "mob-chip-wrap", Children = [.. teamChips] },
                ],
            };
            teamCard.Attributes["data-testid"] = "wallet-team-switcher";
            children.Add(teamCard);
        }

        // Recharge card (disabled on iOS when SupportsExternalTopUp is false)
        if (MobileHost.SupportsExternalTopUp && _status is { Bound: true, Status: "active" } && _rechargeOptions is not null)
        {
            var rechargeChildren = new List<Node>
            {
                new Text(MobileLangResources.Get(MobileLangResourceKind.WalletTopUpTitle)) { Class = "mob-card-title" },
                new Text(MobileLangResources.Get(MobileLangResourceKind.WalletTopUpHint)) { Class = "mob-card-muted" },
            };

            var currencies = BuildCurrencyList(_rechargeOptions);
            if (currencies.Count > 1)
            {
                var currencyChips = new List<Node>();
                foreach (var (code, _) in currencies)
                {
                    var capturedCode = code;
                    var isSel = string.Equals(capturedCode, _selectedPayCurrency, StringComparison.OrdinalIgnoreCase);
                    var chip = new MobileButton
                    {
                        Label = capturedCode,
                        Variant = isSel ? MobileButtonVariant.Filled : MobileButtonVariant.Tinted,
                        OnClick = ev => SelectCurrency(capturedCode),
                    };
                    var chipWrap = new Div { Children = [chip] };
                    chipWrap.Attributes["data-testid"] = $"wallet-currency-{capturedCode}";
                    currencyChips.Add(chipWrap);
                }

                rechargeChildren.Add(new Text(MobileLangResources.Get(MobileLangResourceKind.WalletPayCurrency)) { Class = "mob-section-title" });
                rechargeChildren.Add(new Div { Class = "mob-chip-wrap", Children = [.. currencyChips] });
            }

            var baseCurrency = string.IsNullOrWhiteSpace(_rechargeOptions.Currency) ? "USD" : _rechargeOptions.Currency;
            var rate = ResolveCurrencyRate(currencies, _selectedPayCurrency);
            var amountChips = new List<Node>();
            foreach (var amount in _rechargeOptions.Amounts)
            {
                var capturedAmount = amount;
                var label = FormatMoney(baseCurrency, capturedAmount);
                if (!string.Equals(_selectedPayCurrency, baseCurrency, StringComparison.OrdinalIgnoreCase) && rate > 0m)
                {
                    var converted = FormatMoney(_selectedPayCurrency, Math.Round(capturedAmount * rate, 2, MidpointRounding.AwayFromZero));
                    label = $"{label} (≈ {converted})";
                }

                var chip = new MobileButton
                {
                    Label = label,
                    Variant = capturedAmount == _selectedAmount ? MobileButtonVariant.Filled : MobileButtonVariant.Tinted,
                    OnClick = ev => SelectAmount(capturedAmount),
                };
                var chipWrap = new Div { Children = [chip] };
                chipWrap.Attributes["data-testid"] = $"wallet-tier-{capturedAmount:0}";
                amountChips.Add(chipWrap);
            }

            if (amountChips.Count > 0)
            {
                rechargeChildren.Add(new Div { Class = "mob-chip-wrap", Children = [.. amountChips] });
            }

            var checkoutBtnLabel = BuildCheckoutButtonLabel(baseCurrency, rate);
            var checkoutBtn = new MobileButton
            {
                Label = checkoutBtnLabel,
                Icon = ArcIcons.CreditCard,
                Variant = MobileButtonVariant.Filled,
                FullWidth = true,
                Disabled = _isCheckingOut || _selectedAmount <= 0m || !_rechargeOptions.RechargeEnabled || !_rechargeOptions.CanRecharge,
                IsLoading = _isCheckingOut,
                Class = "mob-btn-stretch",
                OnClick = ev => { _ = StartRechargeAsync(); },
            };
            var checkoutWrap = new Div { Style = "width:100%;", Children = [checkoutBtn] };
            checkoutWrap.Attributes["data-testid"] = "wallet-checkout-btn";
            rechargeChildren.Add(checkoutWrap);

            var rechargeCard = new Div { Class = "mob-card", Children = [.. rechargeChildren] };
            rechargeCard.Attributes["data-testid"] = "wallet-recharge-card";
            children.Add(rechargeCard);
        }

        // Active order status card
        if (MobileHost.SupportsExternalTopUp && _activeOrder is not null)
        {
            var orderStatusText = _activeOrder.Status.ToUpperInvariant() switch
            {
                "PAID" or "COMPLETED" => MobileLangResources.Get(MobileLangResourceKind.WalletOrderPaid),
                "FAILED" => MobileLangResources.Get(MobileLangResourceKind.WalletOrderFailed),
                "EXPIRED" => MobileLangResources.Get(MobileLangResourceKind.WalletOrderExpired),
                "CANCELLED" => MobileLangResources.Get(MobileLangResourceKind.WalletOrderCancelled),
                _ => MobileLangResources.Get(MobileLangResourceKind.WalletOrderPending),
            };
            var orderPillClass = _activeOrder.IsSettled
                ? "mob-pill mob-pill-success"
                : _activeOrder.IsTerminal
                    ? "mob-pill mob-pill-danger"
                    : "mob-pill mob-pill-warning";

            var orderChildren = new List<Node>
            {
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
                                new Text(MobileLangResources.Get(MobileLangResourceKind.WalletOrderTitle)) { Class = "mob-card-title" },
                                new Text($"{_activeOrder.OrderNo} · {FormatMoney(_activeOrder.Currency, _activeOrder.Amount)}") { Class = "mob-card-muted" },
                            ],
                        },
                        new Span { Class = orderPillClass, Children = [new Text(orderStatusText)] },
                    ],
                },
                new MobileButton
                {
                    Label = MobileLangResources.Get(MobileLangResourceKind.WalletCheckPayment),
                    Icon = ArcIcons.RefreshCw,
                    Variant = MobileButtonVariant.Tinted,
                    FullWidth = true,
                    Class = "mob-btn-stretch",
                    OnClick = ev => { _ = CheckOrderStatusAsync(); },
                },
            };

            if (!string.IsNullOrWhiteSpace(_activeCheckout?.CheckoutUrl) && !_activeOrder.IsSettled)
            {
                orderChildren.Add(new MobileButton
                {
                    Label = MobileLangResources.Get(MobileLangResourceKind.WalletReopenCheckout),
                    Variant = MobileButtonVariant.Plain,
                    FullWidth = true,
                    Class = "mob-btn-stretch",
                    OnClick = ev =>
                    {
                        if (Uri.TryCreate(_activeCheckout.CheckoutUrl, UriKind.Absolute, out var uri))
                        {
                            MobileHost.OpenBrowser?.Invoke(uri);
                        }
                    },
                });
            }

            var orderCard = new Div { Class = "mob-card", Children = [.. orderChildren] };
            orderCard.Attributes["data-testid"] = "wallet-order-card";
            children.Add(orderCard);
        }

        // Unbound / not signed-in fallback
        if (_status is { Bound: false } || (!account.IsSignedIn && _status is null))
        {
            var hint = MobileLangResources.Get(MobileHost.SupportsExternalTopUp
                ? MobileLangResourceKind.WalletNotBoundHint
                : MobileLangResourceKind.WalletNotBoundHintReadOnly);
            var unboundChildren = new List<Node>
            {
                new Text(MobileLangResources.Get(MobileLangResourceKind.WalletNotBoundTitle)) { Class = "mob-card-title" },
                new Text(hint) { Class = "mob-card-muted" },
            };
            if (MobileHost.SupportsExternalTopUp && Uri.TryCreate(_status?.BindUrl ?? "https://octoterm.si/integrations/cowork", UriKind.Absolute, out var bindUri))
            {
                unboundChildren.Add(new MobileButton
                {
                    Label = MobileLangResources.Get(MobileLangResourceKind.WalletBindButton),
                    Variant = MobileButtonVariant.Filled,
                    FullWidth = true,
                    Class = "mob-btn-stretch",
                    OnClick = ev => MobileHost.OpenBrowser?.Invoke(bindUri),
                });
            }
            children.Add(new Div { Class = "mob-card", Children = [.. unboundChildren] });
        }

        return new Page
        {
            Title = MobileLangResources.Get(MobileLangResourceKind.WalletTitle),
            SafeAreaTop = SafeArea?.Top ?? 0,
            SafeAreaBottom = SafeArea?.Bottom ?? 0,
            Scrollable = true,
            Header = new Navbar
            {
                Title = MobileLangResources.Get(MobileLangResourceKind.WalletTitle),
                Subtitle = MobileLangResources.Get(MobileLangResourceKind.WalletSubtitle),
                ShowBackButton = true,
                BackLabel = MobileLangResources.Get(MobileLangResourceKind.Back),
                OnBack = () => Navigator?.Back(),
                Trailing = new IconButton
                {
                    Icon = ArcIcons.RefreshCw,
                    Variant = IconButtonVariant.Tinted,
                    AriaLabel = MobileLangResources.Get(MobileLangResourceKind.WalletRefresh),
                    OnClick = ev => { _ = RefreshAsync(); },
                },
            },
            Children = [new Div { Class = "mob-body", Children = [.. children] }],
        };
    }

    private string BuildCheckoutButtonLabel(string baseCurrency, decimal rate)
    {
        if (_isCheckingOut) return MobileLangResources.Get(MobileLangResourceKind.WalletTopUpCreating);
        if (_selectedAmount <= 0m) return MobileLangResources.Get(MobileLangResourceKind.WalletSelectAmount);

        var baseText = FormatMoney(baseCurrency, _selectedAmount);
        if (!string.Equals(_selectedPayCurrency, baseCurrency, StringComparison.OrdinalIgnoreCase) && rate > 0m)
        {
            var converted = FormatMoney(_selectedPayCurrency, Math.Round(_selectedAmount * rate, 2, MidpointRounding.AwayFromZero));
            return MobileLangResources.Format(MobileLangResourceKind.WalletTopUpButtonConvertedFormat, [baseText, converted]);
        }

        return MobileLangResources.Format(MobileLangResourceKind.WalletTopUpButtonFormat, [baseText]);
    }

    private static Node BuildStatTile(string label, string value) =>
        new Div
        {
            Class = "mob-stat-tile",
            Children =
            [
                new Text(label) { Class = "mob-card-muted" },
                new Text(value) { Class = "mob-card-title" },
            ],
        };

    private static List<(string Code, decimal Rate)> BuildCurrencyList(CoWorkRechargeOptionsInfo options)
    {
        var baseCurrency = string.IsNullOrWhiteSpace(options.Currency) ? "USD" : options.Currency.Trim().ToUpperInvariant();
        var list = new List<(string Code, decimal Rate)> { (baseCurrency, 1m) };
        foreach (var pay in options.PayCurrencies)
        {
            if (!list.Any(c => string.Equals(c.Code, pay.Currency, StringComparison.OrdinalIgnoreCase)))
            {
                list.Add((pay.Currency.Trim().ToUpperInvariant(), pay.Rate));
            }
        }
        return list;
    }

    private static decimal ResolveCurrencyRate(List<(string Code, decimal Rate)> currencies, string selected)
    {
        foreach (var (code, rate) in currencies)
        {
            if (string.Equals(code, selected, StringComparison.OrdinalIgnoreCase))
            {
                return rate;
            }
        }
        return 1m;
    }

    internal static string FormatMoney(string? currency, decimal amount)
    {
        var code = string.IsNullOrWhiteSpace(currency) ? "USD" : currency.Trim().ToUpperInvariant();
        var formatted = amount == Math.Truncate(amount)
            ? amount.ToString("0", CultureInfo.InvariantCulture)
            : amount.ToString("0.00", CultureInfo.InvariantCulture);
        return code switch
        {
            "USD" => $"${formatted}",
            "CNY" => $"¥{formatted}",
            "HKD" => $"HK${formatted}",
            "EUR" => $"€{formatted}",
            "GBP" => $"£{formatted}",
            "JPY" => $"¥{amount:0}",
            _ => $"{formatted} {code}",
        };
    }

    internal static string FormatBalance(string? currency, decimal amount)
    {
        var code = string.IsNullOrWhiteSpace(currency) ? "USD" : currency.Trim().ToUpperInvariant();
        var formatted = amount.ToString("0.00", CultureInfo.InvariantCulture);
        return code switch
        {
            "USD" => $"${formatted}",
            "CNY" => $"¥{formatted}",
            "HKD" => $"HK${formatted}",
            "EUR" => $"€{formatted}",
            "GBP" => $"£{formatted}",
            _ => $"{formatted} {code}",
        };
    }
}
