using System.Collections.ObjectModel;
using System.Globalization;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Octopus.App.Remote;
using Octopus.Platform;
using Octopus.Remote.Relay;
using TKCode.Arc;
using TKCode.Arc.Localization;

namespace Octopus.App.Settings.Wallet;

/// <summary>One selectable payment currency pill (USD or an alternative Stripe settlement currency).</summary>
public sealed partial class WalletCurrencyOptionViewModel(
    string code,
    decimal rate,
    bool isSelected,
    Action<string> select) : ObservableObject
{
    public string Code { get; } = code;
    public decimal Rate { get; } = rate;
    public string Label => Code;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ButtonVariant))]
    public partial bool IsSelected { get; set; } = isSelected;

    public ButtonVariant ButtonVariant => IsSelected ? ButtonVariant.Primary : ButtonVariant.Secondary;

    [RelayCommand]
    private void Select() => select(Code);
}

/// <summary>One preset recharge amount tier card (e.g. $10, $20, $50).</summary>
public sealed partial class WalletAmountOptionViewModel(
    decimal amount,
    string baseCurrency,
    string? payCurrency,
    decimal payRate,
    bool isSelected,
    Action<decimal> select) : ObservableObject
{
    public decimal Amount { get; } = amount;

    public string PrimaryText { get; } = FormatMoney(baseCurrency, amount);

    public string? SecondaryText { get; } = !string.IsNullOrEmpty(payCurrency)
        && !string.Equals(payCurrency, baseCurrency, StringComparison.OrdinalIgnoreCase)
        && payRate > 0m
            ? $"≈ {FormatMoney(payCurrency, Math.Round(amount * payRate, 2, MidpointRounding.AwayFromZero))}"
            : null;

    public bool HasSecondaryText => !string.IsNullOrEmpty(SecondaryText);

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ButtonVariant))]
    public partial bool IsSelected { get; set; } = isSelected;

    public ButtonVariant ButtonVariant => IsSelected ? ButtonVariant.Primary : ButtonVariant.Secondary;

    [RelayCommand]
    private void Select() => select(Amount);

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

/// <summary>
/// Dedicated Desktop Wallet page for signed-in devices: displays live CoWork wallet balances, Team selection,
/// direct Stripe recharge tiers, Checkout launch, and automatic post-payment order status polling.
/// </summary>
public sealed partial class WalletSettingsViewModel : ObservableObject, IDisposable
{
    private readonly ICoWorkWalletService _wallet;
    private readonly IFileOpener? _opener;
    private readonly TimeSpan _pollInterval;
    private bool _suppressTeamSelect;
    private string? _syncedTeamId;
    private string? _pendingTeamId;
    private bool _disposed;
    private CancellationTokenSource? _pollCts;
    private CoWorkRechargeOptionsInfo? _rechargeOptions;
    private CoWorkRechargeCheckoutInfo? _activeCheckout;
    private CoWorkRechargeOrderInfo? _activeOrder;

    public WalletSettingsViewModel(
        ICoWorkWalletService wallet,
        IFileOpener? opener = null)
        : this(wallet, opener, TimeSpan.FromSeconds(3), autoLoad: true)
    {
    }

    internal WalletSettingsViewModel(
        ICoWorkWalletService wallet,
        IFileOpener? opener,
        TimeSpan pollInterval,
        bool autoLoad)
    {
        _wallet = wallet;
        _opener = opener;
        _pollInterval = pollInterval;
        _wallet.Changed += OnWalletChanged;
        ArcLanguage.Changed += OnLanguageChanged;
        SyncFromWalletState();
        if (_wallet.CachedRechargeOptions is { } cachedOptions)
        {
            ApplyRechargeOptions(new CoWorkRechargeOptionsResult(true, cachedOptions, null));
        }
        if (autoLoad)
        {
            _ = RefreshAsync();
        }
    }

    public ObservableCollection<SelectOption> TeamOptions { get; } = [];
    public ObservableCollection<WalletCurrencyOptionViewModel> CurrencyOptions { get; } = [];
    public ObservableCollection<WalletAmountOptionViewModel> AmountOptions { get; } = [];

    [ObservableProperty] public partial bool IsBusy { get; set; }
    [ObservableProperty] public partial bool IsCheckingOut { get; set; }
    [ObservableProperty] public partial bool IsPollingOrder { get; set; }
    [ObservableProperty] public partial string? SelectedTeamId { get; set; }
    [ObservableProperty] public partial decimal SelectedAmount { get; set; }
    [ObservableProperty] public partial string SelectedPayCurrency { get; set; } = "USD";
    [ObservableProperty] public partial string? ErrorText { get; set; }
    [ObservableProperty] public partial string? NoticeText { get; set; }
    [ObservableProperty] public partial AlertTone NoticeTone { get; set; } = AlertTone.Info;

    // Localized headings & labels
    public string PageTitle => SettingsText.Get("钱包", "Wallet");
    public string PageSubtitle => SettingsText.Get("查看 CoWork 账户余额，并为当前计费团队直接充值。", "View your CoWork wallet balance and top up your active billing team directly.");
    public string RefreshLabel => SettingsText.Get("刷新", "Refresh");
    public string OpenCoWorkLabel => SettingsText.Get("前往 CoWork", "Open CoWork");
    public string BindCoWorkLabel => SettingsText.Get("前往绑定 CoWork", "Link CoWork Account");
    public string SignInRequiredTitle => SettingsText.Get("请先登录 Octopus 账号", "Sign in to Octopus first");
    public string SignInRequiredHint => SettingsText.Get("钱包功能仅对已登录设备开放。点击右上角账号按钮完成登录后即可查看余额并充值。", "Wallet is available on signed-in devices. Sign in from the top-right account menu to view balances and top up.");
    public string NotBoundTitle => SettingsText.Get("尚未绑定 CoWork 账号", "CoWork account not linked");
    public string NotBoundHint => SettingsText.Get("绑定 CoWork 账号后即可查看实时余额并在客户端直接充值。", "Link your CoWork account to view live balances and recharge directly from Octopus.");
    public string ReauthRequiredTitle => SettingsText.Get("CoWork 授权已失效", "CoWork authorization expired");
    public string ReauthRequiredHint => SettingsText.Get("请重新授权绑定 CoWork 账号，以恢复余额查询与充值功能。", "Re-authorize your CoWork binding to restore wallet access and top-up.");
    public string AvailableBalanceLabel => SettingsText.Get("可用余额", "Available Balance");
    public string CashBalanceLabel => SettingsText.Get("现金余额", "Cash");
    public string GiftBalanceLabel => SettingsText.Get("赠送额度", "Gift Credit");
    public string FrozenAmountLabel => SettingsText.Get("冻结中", "Frozen");
    public string TotalConsumedLabel => SettingsText.Get("累计消耗", "Total Consumed");
    public string BillingTeamLabel => SettingsText.Get("计费团队", "Billing Team");
    public string RechargeSectionTitle => SettingsText.Get("快捷充值", "Top Up Balance");
    public string RechargeSectionHint => SettingsText.Get("选择充值档位后将打开 Stripe 安全收银台，支付完成余额自动到账。", "Choose an amount to open Stripe Checkout. Your balance updates automatically after payment.");
    public string PayCurrencyLabel => SettingsText.Get("支付币种", "Payment Currency");
    public string OrderStatusTitle => SettingsText.Get("最近充值订单", "Recent Top-Up Order");
    public string ReopenCheckoutLabel => SettingsText.Get("重新打开支付页", "Reopen Checkout");
    public string CheckOrderLabel => SettingsText.Get("刷新订单状态", "Check Payment");

    public bool IsSignedIn => _wallet.IsSignedIn;
    public bool IsBound => _wallet.Status is { Bound: true };
    public bool IsActive => _wallet.Status is { Bound: true, Status: "active" };
    public bool IsReauthRequired => _wallet.Status is { Bound: true } s && !string.Equals(s.Status, "active", StringComparison.OrdinalIgnoreCase);
    public bool ShowNotSignedIn => !IsSignedIn;
    public bool ShowNotBound => IsSignedIn && !IsBound;
    public bool ShowReauthRequired => IsSignedIn && IsReauthRequired;
    public bool ShowWalletContent => IsSignedIn && IsActive;
    public bool HasTeams => TeamOptions.Count > 0;
    public bool HasMultipleCurrencies => CurrencyOptions.Count > 1;
    public bool HasAmountOptions => AmountOptions.Count > 0;
    public bool HasError => !string.IsNullOrWhiteSpace(ErrorText);
    public bool HasNotice => !string.IsNullOrWhiteSpace(NoticeText);
    public bool HasActiveOrder => _activeCheckout is not null || _activeOrder is not null;
    public bool CanReopenCheckout => !string.IsNullOrWhiteSpace(_activeCheckout?.CheckoutUrl) && !(_activeOrder?.IsSettled ?? false);

    public string AvailableBalanceText => _wallet.Status?.Wallet is { } w
        ? WalletAmountOptionViewModel.FormatBalance(w.Currency, w.AvailableBalance)
        : "$0.00";

    public string CashBalanceText => _wallet.Status?.Wallet is { } w
        ? WalletAmountOptionViewModel.FormatBalance(w.Currency, w.CashBalance)
        : "$0.00";

    public string GiftBalanceText => _wallet.Status?.Wallet is { } w
        ? WalletAmountOptionViewModel.FormatBalance(w.Currency, w.GiftBalance)
        : "$0.00";

    public string FrozenAmountText => _wallet.Status?.Wallet is { } w
        ? WalletAmountOptionViewModel.FormatBalance(w.Currency, w.FrozenAmount)
        : "$0.00";

    public string TotalConsumedText => _wallet.Status?.Wallet is { } w
        ? WalletAmountOptionViewModel.FormatBalance(w.Currency, w.TotalConsumed)
        : "$0.00";

    public string AccountIdentityText
    {
        get
        {
            var s = _wallet.Status;
            if (s is null) return "";
            var parts = new List<string>();
            if (!string.IsNullOrWhiteSpace(s.CoWorkDisplayName)) parts.Add(s.CoWorkDisplayName);
            if (!string.IsNullOrWhiteSpace(s.CoWorkEmail)
                && !string.Equals(s.CoWorkEmail, s.CoWorkDisplayName, StringComparison.OrdinalIgnoreCase))
            {
                parts.Add(s.CoWorkEmail);
            }
            if (!string.IsNullOrWhiteSpace(s.SelectedTeamName))
            {
                var teamText = string.IsNullOrWhiteSpace(s.TeamRole)
                    ? s.SelectedTeamName
                    : $"{s.SelectedTeamName} ({s.TeamRole})";
                parts.Add(teamText);
            }
            return string.Join(" · ", parts);
        }
    }

    public string StatusBadgeText => IsActive
        ? SettingsText.Get("已连接", "Connected")
        : IsReauthRequired
            ? SettingsText.Get("需重新授权", "Re-auth needed")
            : SettingsText.Get("未绑定", "Not linked");

    public BadgeTone StatusBadgeTone => IsActive ? BadgeTone.Success : IsReauthRequired ? BadgeTone.Warning : BadgeTone.Neutral;

    public string? BlockedNoticeText
    {
        get
        {
            if (_rechargeOptions is not { } opt) return null;
            if (!opt.RechargeEnabled)
            {
                return SettingsText.Get("当前 CoWork 平台未开启在线充值（Stripe 未配置）。", "Online recharge is currently unavailable on CoWork.");
            }
            if (!opt.CanRecharge)
            {
                return opt.BlockedReason switch
                {
                    "role" => SettingsText.Get("只有当前计费团队的 Owner 或 Admin 才能发起充值。", "Only Team Owners or Admins can top up this team's wallet."),
                    "wallet" => SettingsText.Get("当前团队未启用钱包，无法充值。", "This team does not have an active wallet available for top-up."),
                    _ => SettingsText.Get("当前团队暂不支持在线充值。", "Top-up is currently unavailable for this team."),
                };
            }
            return null;
        }
    }

    public bool HasBlockedNotice => !string.IsNullOrEmpty(BlockedNoticeText);

    public bool CanSubmitRecharge =>
        ShowWalletContent
        && !IsBusy
        && !IsCheckingOut
        && _rechargeOptions is { RechargeEnabled: true, CanRecharge: true }
        && SelectedAmount > 0m;

    public string RechargeButtonText
    {
        get
        {
            if (IsCheckingOut)
            {
                return SettingsText.Get("正在创建支付订单…", "Creating checkout session…");
            }
            if (SelectedAmount <= 0m)
            {
                return SettingsText.Get("选择充值金额", "Select an amount");
            }

            var baseCurrency = _rechargeOptions?.Currency ?? _wallet.Status?.Wallet?.Currency ?? "USD";
            var baseFormatted = WalletAmountOptionViewModel.FormatMoney(baseCurrency, SelectedAmount);
            var selectedRate = GetSelectedCurrencyRate();
            if (!string.Equals(SelectedPayCurrency, baseCurrency, StringComparison.OrdinalIgnoreCase) && selectedRate > 0m)
            {
                var converted = WalletAmountOptionViewModel.FormatMoney(
                    SelectedPayCurrency,
                    Math.Round(SelectedAmount * selectedRate, 2, MidpointRounding.AwayFromZero));
                return SettingsText.Get(
                    $"立即充值 {baseFormatted}（约 {converted}）",
                    $"Pay {baseFormatted} (≈ {converted})");
            }

            return SettingsText.Get($"立即充值 {baseFormatted}", $"Top Up {baseFormatted}");
        }
    }

    public string ActiveOrderNo => _activeOrder?.OrderNo ?? _activeCheckout?.OrderNo ?? "";

    public string ActiveOrderAmountText
    {
        get
        {
            var amount = _activeOrder?.Amount ?? _activeCheckout?.Amount ?? 0m;
            var currency = _activeOrder?.Currency ?? _activeCheckout?.Currency ?? "USD";
            var baseText = WalletAmountOptionViewModel.FormatMoney(currency, amount);
            var payCurrency = _activeOrder?.PayCurrency ?? _activeCheckout?.PayCurrency;
            var payAmount = _activeOrder?.PayAmount ?? _activeCheckout?.PayAmount;
            if (!string.IsNullOrEmpty(payCurrency)
                && !string.Equals(payCurrency, currency, StringComparison.OrdinalIgnoreCase)
                && payAmount is > 0m)
            {
                return $"{baseText} ({WalletAmountOptionViewModel.FormatMoney(payCurrency, payAmount.Value)})";
            }
            return baseText;
        }
    }

    public string ActiveOrderStatusText
    {
        get
        {
            var status = _activeOrder?.Status ?? "Pending";
            return status.ToUpperInvariant() switch
            {
                "PAID" or "COMPLETED" => SettingsText.Get("已到账", "Paid"),
                "FAILED" => SettingsText.Get("支付失败", "Failed"),
                "EXPIRED" => SettingsText.Get("已过期", "Expired"),
                "CANCELLED" => SettingsText.Get("已取消", "Cancelled"),
                _ => IsPollingOrder
                    ? SettingsText.Get("等待支付确认…", "Waiting for payment…")
                    : SettingsText.Get("待支付", "Pending"),
            };
        }
    }

    public BadgeTone ActiveOrderStatusTone
    {
        get
        {
            var status = _activeOrder?.Status ?? "Pending";
            return status.ToUpperInvariant() switch
            {
                "PAID" or "COMPLETED" => BadgeTone.Success,
                "FAILED" or "EXPIRED" or "CANCELLED" => BadgeTone.Danger,
                _ => BadgeTone.Warning,
            };
        }
    }

    partial void OnSelectedTeamIdChanged(string? value)
    {
        if (_suppressTeamSelect || string.IsNullOrWhiteSpace(value)) return;
        if (string.Equals(value, _syncedTeamId, StringComparison.Ordinal)
            || string.Equals(value, _pendingTeamId, StringComparison.Ordinal))
        {
            return;
        }
        _pendingTeamId = value;
        _ = SwitchTeamAsync(value);
    }

    partial void OnIsBusyChanged(bool value) => NotifyComputedProperties();
    partial void OnIsCheckingOutChanged(bool value) => NotifyComputedProperties();
    partial void OnIsPollingOrderChanged(bool value) => NotifyComputedProperties();
    partial void OnSelectedAmountChanged(decimal value) => NotifyComputedProperties();
    partial void OnSelectedPayCurrencyChanged(string value) => NotifyComputedProperties();
    partial void OnErrorTextChanged(string? value) => OnPropertyChanged(nameof(HasError));
    partial void OnNoticeTextChanged(string? value) => OnPropertyChanged(nameof(HasNotice));

    [RelayCommand]
    public async Task RefreshAsync()
    {
        if (IsBusy) return;
        IsBusy = true;
        ErrorText = null;
        try
        {
            var refreshTask = CaptureAsync(_wallet.RefreshStatusAsync(autoSyncProviders: false));
            var optionsTask = _wallet.IsSignedIn ? CaptureAsync(_wallet.GetRechargeOptionsAsync()) : null;
            var refresh = await refreshTask.ConfigureAwait(false);
            if (refresh.Error is not null)
            {
                throw refresh.Error;
            }

            if (_wallet.Status is { Bound: true, Status: "active" })
            {
                CoWorkRechargeOptionsResult? optResult = null;
                if (optionsTask is not null)
                {
                    var options = await optionsTask.ConfigureAwait(false);
                    if (options.Error is not null)
                    {
                        throw options.Error;
                    }
                    optResult = options.Value;
                }
                if (optResult is not null)
                {
                    await RunOnUiAsync(() => ApplyRechargeOptions(optResult)).ConfigureAwait(false);
                }
            }
            else
            {
                await RunOnUiAsync(() =>
                {
                    _rechargeOptions = null;
                    CurrencyOptions.Clear();
                    AmountOptions.Clear();
                    SelectedAmount = 0m;
                }).ConfigureAwait(false);
            }
        }
        catch (Exception ex)
        {
            await RunOnUiAsync(() => ErrorText = ex.Message).ConfigureAwait(false);
        }
        finally
        {
            await RunOnUiAsync(() =>
            {
                IsBusy = false;
                SyncFromWalletState();
            }).ConfigureAwait(false);
        }
    }

    [RelayCommand]
    private void OpenBindPage()
    {
        var url = _wallet.GetBindPageUrl();
        if (!string.IsNullOrWhiteSpace(url))
        {
            _opener?.OpenUrl(url);
        }
    }

    [RelayCommand]
    private void OpenCoWorkSite()
    {
        var baseUrl = _wallet.Status?.GatewayBaseUrl;
        if (!string.IsNullOrWhiteSpace(baseUrl))
        {
            _opener?.OpenUrl(baseUrl);
        }
        else
        {
            OpenBindPage();
        }
    }

    [RelayCommand]
    public async Task StartRechargeAsync()
    {
        if (!CanSubmitRecharge) return;
        IsCheckingOut = true;
        ErrorText = null;
        NoticeText = null;
        try
        {
            var baseCurrency = _rechargeOptions?.Currency ?? "USD";
            var requestCurrency = string.Equals(SelectedPayCurrency, baseCurrency, StringComparison.OrdinalIgnoreCase)
                ? null
                : SelectedPayCurrency;
            var result = await _wallet.CreateRechargeCheckoutAsync(SelectedAmount, requestCurrency).ConfigureAwait(false);
            if (!result.Succeeded || result.Checkout is null)
            {
                await RunOnUiAsync(() => ErrorText = FormatRechargeError(result.Error, result.Detail)).ConfigureAwait(false);
                return;
            }

            var checkout = result.Checkout;
            await RunOnUiAsync(() =>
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
                NoticeTone = AlertTone.Info;
                NoticeText = SettingsText.Get(
                    "已打开 Stripe 支付页面，完成支付后余额将自动刷新。",
                    "Stripe Checkout opened in your browser. Your balance will refresh automatically once paid.");
                NotifyComputedProperties();
            }).ConfigureAwait(false);

            _opener?.OpenUrl(checkout.CheckoutUrl);
            StartOrderPolling(checkout.OrderNo);
        }
        catch (Exception ex)
        {
            await RunOnUiAsync(() => ErrorText = ex.Message).ConfigureAwait(false);
        }
        finally
        {
            await RunOnUiAsync(() => IsCheckingOut = false).ConfigureAwait(false);
        }
    }

    [RelayCommand]
    private void ReopenCheckout()
    {
        if (!string.IsNullOrWhiteSpace(_activeCheckout?.CheckoutUrl))
        {
            _opener?.OpenUrl(_activeCheckout.CheckoutUrl);
        }
    }

    [RelayCommand]
    public async Task CheckOrderStatusAsync()
    {
        var orderNo = ActiveOrderNo;
        if (string.IsNullOrWhiteSpace(orderNo)) return;
        ErrorText = null;
        var res = await _wallet.GetRechargeOrderAsync(orderNo).ConfigureAwait(false);
        if (!res.Succeeded || res.Order is null)
        {
            await RunOnUiAsync(() => ErrorText = FormatRechargeError(res.Error, res.Detail)).ConfigureAwait(false);
            return;
        }

        await ApplyOrderResultAsync(res.Order).ConfigureAwait(false);
    }

    private async Task SwitchTeamAsync(string teamId)
    {
        IsBusy = true;
        ErrorText = null;
        try
        {
            var (ok, error) = await _wallet.SelectTeamAsync(teamId).ConfigureAwait(false);
            if (!ok)
            {
                await RunOnUiAsync(() => ErrorText = FormatRechargeError(error, null)).ConfigureAwait(false);
                return;
            }

            var optResult = await _wallet.GetRechargeOptionsAsync().ConfigureAwait(false);
            await RunOnUiAsync(() => ApplyRechargeOptions(optResult)).ConfigureAwait(false);
        }
        finally
        {
            await RunOnUiAsync(() =>
            {
                if (string.Equals(_pendingTeamId, teamId, StringComparison.Ordinal))
                {
                    _pendingTeamId = null;
                }
                IsBusy = false;
                SyncFromWalletState();
            }).ConfigureAwait(false);
        }
    }

    private void StartOrderPolling(string orderNo)
    {
        CancelOrderPolling();
        var cts = new CancellationTokenSource();
        _pollCts = cts;
        _ = PollOrderLoopAsync(orderNo, cts);
    }

    private async Task PollOrderLoopAsync(string orderNo, CancellationTokenSource cts)
    {
        await RunOnUiAsync(() => IsPollingOrder = true).ConfigureAwait(false);
        try
        {
            for (var attempt = 0; attempt < 60 && !cts.IsCancellationRequested && !_disposed; attempt++)
            {
                await Task.Delay(_pollInterval, cts.Token).ConfigureAwait(false);
                var res = await _wallet.GetRechargeOrderAsync(orderNo, cts.Token).ConfigureAwait(false);
                if (res.Succeeded && res.Order is { } order)
                {
                    await ApplyOrderResultAsync(order).ConfigureAwait(false);
                    if (order.IsTerminal)
                    {
                        break;
                    }
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            if (ReferenceEquals(_pollCts, cts))
            {
                _pollCts = null;
            }
            cts.Dispose();
            if (!_disposed)
            {
                await RunOnUiAsync(() => IsPollingOrder = false).ConfigureAwait(false);
            }
        }
    }

    private async Task ApplyOrderResultAsync(CoWorkRechargeOrderInfo order)
    {
        var wasSettled = _activeOrder?.IsSettled ?? false;
        await RunOnUiAsync(() =>
        {
            _activeOrder = order;
            if (order.IsSettled)
            {
                NoticeTone = AlertTone.Success;
                var credited = WalletAmountOptionViewModel.FormatMoney(order.Currency, order.ActualAmount > 0m ? order.ActualAmount : order.Amount);
                NoticeText = SettingsText.Get(
                    $"充值成功！已到账 {credited}，余额已刷新。",
                    $"Payment received! {credited} has been added to your wallet.");
            }
            else if (order.IsTerminal)
            {
                NoticeTone = AlertTone.Warning;
                NoticeText = SettingsText.Get(
                    $"订单 {order.OrderNo} 状态：{ActiveOrderStatusText}。",
                    $"Order {order.OrderNo} status: {ActiveOrderStatusText}.");
            }
            NotifyComputedProperties();
        }).ConfigureAwait(false);

        if (order.IsSettled && !wasSettled)
        {
            CancelOrderPolling();
            await _wallet.RefreshStatusAsync(autoSyncProviders: false).ConfigureAwait(false);
        }
    }

    private void ApplyRechargeOptions(CoWorkRechargeOptionsResult result)
    {
        if (!result.Succeeded || result.Options is null)
        {
            _rechargeOptions = null;
            CurrencyOptions.Clear();
            AmountOptions.Clear();
            SelectedAmount = 0m;
            if (!string.IsNullOrWhiteSpace(result.Error))
            {
                ErrorText = FormatRechargeError(result.Error, result.Detail);
            }
            NotifyComputedProperties();
            return;
        }

        _rechargeOptions = result.Options;
        var baseCurrency = string.IsNullOrWhiteSpace(result.Options.Currency) ? "USD" : result.Options.Currency;

        CurrencyOptions.Clear();
        var availableCurrencies = new List<(string Code, decimal Rate)> { (baseCurrency, 1m) };
        foreach (var pay in result.Options.PayCurrencies)
        {
            if (!availableCurrencies.Any(c => string.Equals(c.Code, pay.Currency, StringComparison.OrdinalIgnoreCase)))
            {
                availableCurrencies.Add((pay.Currency, pay.Rate));
            }
        }

        if (!availableCurrencies.Any(c => string.Equals(c.Code, SelectedPayCurrency, StringComparison.OrdinalIgnoreCase)))
        {
            SelectedPayCurrency = baseCurrency;
        }

        foreach (var (code, rate) in availableCurrencies)
        {
            CurrencyOptions.Add(new WalletCurrencyOptionViewModel(
                code,
                rate,
                string.Equals(code, SelectedPayCurrency, StringComparison.OrdinalIgnoreCase),
                SelectCurrency));
        }

        var amounts = result.Options.Amounts;
        if (amounts.Count > 0 && !amounts.Contains(SelectedAmount))
        {
            SelectedAmount = amounts.Contains(20m) ? 20m : amounts[0];
        }
        else if (amounts.Count == 0)
        {
            SelectedAmount = 0m;
        }

        RebuildAmountOptions();
        NotifyComputedProperties();
    }

    private void SelectCurrency(string currency)
    {
        SelectedPayCurrency = currency;
        foreach (var option in CurrencyOptions)
        {
            option.IsSelected = string.Equals(option.Code, currency, StringComparison.OrdinalIgnoreCase);
        }
        RebuildAmountOptions();
        NotifyComputedProperties();
    }

    private void SelectAmount(decimal amount)
    {
        SelectedAmount = amount;
        foreach (var option in AmountOptions)
        {
            option.IsSelected = option.Amount == amount;
        }
        NotifyComputedProperties();
    }

    private void RebuildAmountOptions()
    {
        AmountOptions.Clear();
        if (_rechargeOptions is null) return;
        var baseCurrency = string.IsNullOrWhiteSpace(_rechargeOptions.Currency) ? "USD" : _rechargeOptions.Currency;
        var rate = GetSelectedCurrencyRate();
        foreach (var amount in _rechargeOptions.Amounts)
        {
            AmountOptions.Add(new WalletAmountOptionViewModel(
                amount,
                baseCurrency,
                SelectedPayCurrency,
                rate,
                amount == SelectedAmount,
                SelectAmount));
        }
    }

    private decimal GetSelectedCurrencyRate()
    {
        var match = CurrencyOptions.FirstOrDefault(c => string.Equals(c.Code, SelectedPayCurrency, StringComparison.OrdinalIgnoreCase));
        return match?.Rate ?? 1m;
    }

    private void SyncFromWalletState()
    {
        _suppressTeamSelect = true;
        try
        {
            var desired = _wallet.Teams
                .Select(team => new SelectOption(
                    team.Id,
                    string.IsNullOrWhiteSpace(team.Role) ? team.Name : $"{team.Name} ({team.Role})"))
                .ToArray();
            if (!TeamOptions.SequenceEqual(desired))
            {
                TeamOptions.Clear();
                foreach (var option in desired)
                {
                    TeamOptions.Add(option);
                }
            }

            var selected = _wallet.Status?.SelectedTeamId
                ?? _wallet.Teams.FirstOrDefault(t => t.IsSelected)?.Id
                ?? _wallet.Teams.FirstOrDefault()?.Id;
            _syncedTeamId = selected;
            if (!string.Equals(SelectedTeamId, selected, StringComparison.Ordinal))
            {
                SelectedTeamId = selected;
            }
        }
        finally
        {
            _suppressTeamSelect = false;
        }

        NotifyComputedProperties();
    }

    private string FormatRechargeError(string? error, string? detail)
    {
        if (!string.IsNullOrWhiteSpace(detail))
        {
            return detail;
        }

        return error switch
        {
            "not_signed_in" => SignInRequiredHint,
            "cowork_not_bound" => NotBoundHint,
            "cowork_reauth_required" => ReauthRequiredHint,
            "team_context_required" => SettingsText.Get("请先选择计费团队后再试。", "Select a billing team before recharging."),
            "recharge_forbidden" => SettingsText.Get("只有当前团队的 Owner 或 Admin 可以充值。", "Only Team Owners or Admins can recharge."),
            "recharge_unavailable" => SettingsText.Get("在线充值服务暂不可用，请稍后再试。", "Online recharge is temporarily unavailable."),
            "invalid_amount" => SettingsText.Get("请选择有效的充值档位。", "Choose a valid recharge amount."),
            "network_error" or "cowork_unavailable" => SettingsText.Get("无法连接到钱包服务，请检查网络后重试。", "Could not reach the wallet service. Check your connection and try again."),
            _ => SettingsText.Get($"操作失败：{error ?? "未知错误"}", $"Request failed: {error ?? "unknown error"}"),
        };
    }

    private void OnWalletChanged(object? sender, EventArgs e)
    {
        if (_disposed) return;
        _ = RunOnUiAsync(SyncFromWalletState);
    }

    private void OnLanguageChanged(object? sender, LanguageChangedEventArgs e)
    {
        if (_disposed) return;
        _ = RunOnUiAsync(NotifyComputedProperties);
    }

    private void NotifyComputedProperties()
    {
        OnPropertyChanged(nameof(PageTitle));
        OnPropertyChanged(nameof(PageSubtitle));
        OnPropertyChanged(nameof(RefreshLabel));
        OnPropertyChanged(nameof(OpenCoWorkLabel));
        OnPropertyChanged(nameof(BindCoWorkLabel));
        OnPropertyChanged(nameof(SignInRequiredTitle));
        OnPropertyChanged(nameof(SignInRequiredHint));
        OnPropertyChanged(nameof(NotBoundTitle));
        OnPropertyChanged(nameof(NotBoundHint));
        OnPropertyChanged(nameof(ReauthRequiredTitle));
        OnPropertyChanged(nameof(ReauthRequiredHint));
        OnPropertyChanged(nameof(AvailableBalanceLabel));
        OnPropertyChanged(nameof(CashBalanceLabel));
        OnPropertyChanged(nameof(GiftBalanceLabel));
        OnPropertyChanged(nameof(FrozenAmountLabel));
        OnPropertyChanged(nameof(TotalConsumedLabel));
        OnPropertyChanged(nameof(BillingTeamLabel));
        OnPropertyChanged(nameof(RechargeSectionTitle));
        OnPropertyChanged(nameof(RechargeSectionHint));
        OnPropertyChanged(nameof(PayCurrencyLabel));
        OnPropertyChanged(nameof(OrderStatusTitle));
        OnPropertyChanged(nameof(ReopenCheckoutLabel));
        OnPropertyChanged(nameof(CheckOrderLabel));
        OnPropertyChanged(nameof(IsSignedIn));
        OnPropertyChanged(nameof(IsBound));
        OnPropertyChanged(nameof(IsActive));
        OnPropertyChanged(nameof(IsReauthRequired));
        OnPropertyChanged(nameof(ShowNotSignedIn));
        OnPropertyChanged(nameof(ShowNotBound));
        OnPropertyChanged(nameof(ShowReauthRequired));
        OnPropertyChanged(nameof(ShowWalletContent));
        OnPropertyChanged(nameof(HasTeams));
        OnPropertyChanged(nameof(HasMultipleCurrencies));
        OnPropertyChanged(nameof(HasAmountOptions));
        OnPropertyChanged(nameof(HasActiveOrder));
        OnPropertyChanged(nameof(CanReopenCheckout));
        OnPropertyChanged(nameof(AvailableBalanceText));
        OnPropertyChanged(nameof(CashBalanceText));
        OnPropertyChanged(nameof(GiftBalanceText));
        OnPropertyChanged(nameof(FrozenAmountText));
        OnPropertyChanged(nameof(TotalConsumedText));
        OnPropertyChanged(nameof(AccountIdentityText));
        OnPropertyChanged(nameof(StatusBadgeText));
        OnPropertyChanged(nameof(StatusBadgeTone));
        OnPropertyChanged(nameof(BlockedNoticeText));
        OnPropertyChanged(nameof(HasBlockedNotice));
        OnPropertyChanged(nameof(CanSubmitRecharge));
        OnPropertyChanged(nameof(RechargeButtonText));
        OnPropertyChanged(nameof(ActiveOrderNo));
        OnPropertyChanged(nameof(ActiveOrderAmountText));
        OnPropertyChanged(nameof(ActiveOrderStatusText));
        OnPropertyChanged(nameof(ActiveOrderStatusTone));
    }

    private static async Task<(T? Value, Exception? Error)> CaptureAsync<T>(Task<T> task)
    {
        try
        {
            return (await task.ConfigureAwait(false), null);
        }
        catch (Exception ex)
        {
            return (default, ex);
        }
    }

    private static Task RunOnUiAsync(Action action)
    {
        if (Dispatcher.UIThread.CheckAccess())
        {
            action();
            return Task.CompletedTask;
        }
        return Dispatcher.UIThread.InvokeAsync(action).GetTask();
    }

    private void CancelOrderPolling()
    {
        try
        {
            _pollCts?.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }
    }

    public void Dispose()
    {
        _disposed = true;
        CancelOrderPolling();
        _wallet.Changed -= OnWalletChanged;
        ArcLanguage.Changed -= OnLanguageChanged;
    }
}
