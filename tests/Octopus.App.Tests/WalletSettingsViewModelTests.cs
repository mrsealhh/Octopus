using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Octopus.App.Remote;
using Octopus.App.Settings.Wallet;
using Octopus.Platform;
using Octopus.Remote.Relay;
using Xunit;

namespace Octopus.App.Tests;

public sealed class WalletSettingsViewModelTests
{
    [Fact]
    public async Task WalletViewModel_LoadsBalanceSwitchesCurrencyAndPollsCheckoutToSettlement()
    {
        var wallet = new FakeWalletService();
        var opener = new RecordingFileOpener();

        using var vm = new WalletSettingsViewModel(wallet, opener, TimeSpan.FromMilliseconds(15), autoLoad: false);
        await vm.RefreshAsync();

        Assert.True(vm.ShowWalletContent);
        Assert.Equal("$25.50", vm.AvailableBalanceText);
        Assert.Equal("$20.00", vm.CashBalanceText);
        Assert.Equal("$5.50", vm.GiftBalanceText);
        Assert.True(vm.HasTeams);
        Assert.True(vm.HasMultipleCurrencies);
        Assert.True(vm.CanSubmitRecharge);

        // Pick HKD and $50 tier -> shows converted HKD amount.
        vm.CurrencyOptions.First(c => c.Code == "HKD").SelectCommand.Execute(null);
        var tier50 = vm.AmountOptions.First(a => a.Amount == 50m);
        tier50.SelectCommand.Execute(null);
        Assert.Equal(50m, vm.SelectedAmount);
        Assert.Contains("HK$390", tier50.SecondaryText);

        // Start checkout -> launches Stripe Checkout URL and records pending order.
        await vm.StartRechargeAsync();
        Assert.Equal("https://checkout.stripe.com/c/pay/RC-DESK-1", opener.LastUrl);
        Assert.True(vm.HasActiveOrder);
        Assert.Equal("RC-DESK-1", vm.ActiveOrderNo);

        // Complete order -> polling settles and refreshes wallet balance ($25.50 + $50 = $75.50).
        wallet.MarkPaid();
        await vm.CheckOrderStatusAsync();
        Assert.Equal("$75.50", vm.AvailableBalanceText);
    }

    [AvaloniaFact]
    public async Task WalletPage_KeepsTeamSelectionStableAfterRefresh()
    {
        var wallet = new FakeWalletService();
        var opener = new RecordingFileOpener();
        using var vm = new WalletSettingsViewModel(wallet, opener, TimeSpan.FromMilliseconds(15), autoLoad: false);
        var page = new WalletPageView { DataContext = vm };
        var window = new Window { Width = 1100, Height = 700, Content = page };
        try
        {
            window.Show();
            await vm.RefreshAsync();
            Dispatcher.UIThread.RunJobs();

            var select = page.GetVisualDescendants().OfType<TKCode.Arc.Select>().Single(s => s.Name == "WalletTeamSelect");
            Assert.Equal("team-1", select.SelectedValue);
            Assert.Equal(0, wallet.SelectTeamCalls);

            Dispatcher.UIThread.RunJobs();
            Assert.Equal("team-1", vm.SelectedTeamId);
            Assert.Equal(0, wallet.SelectTeamCalls);
        }
        finally
        {
            window.Close();
        }
    }


    [AvaloniaFact]
    public async Task WalletPage_ManualTeamSelectionStillSwitchesOnce()
    {
        var wallet = new FakeWalletService();
        var opener = new RecordingFileOpener();
        using var vm = new WalletSettingsViewModel(wallet, opener, TimeSpan.FromMilliseconds(15), autoLoad: false);
        var page = new WalletPageView { DataContext = vm };
        var window = new Window { Width = 1100, Height = 700, Content = page };
        try
        {
            window.Show();
            await vm.RefreshAsync();
            Dispatcher.UIThread.RunJobs();

            vm.SelectedTeamId = "team-2";
            for (var i = 0; i < 20 && wallet.SelectTeamCalls == 0; i++)
            {
                Dispatcher.UIThread.RunJobs();
                await Task.Delay(10);
            }
            Dispatcher.UIThread.RunJobs();

            Assert.Equal(1, wallet.SelectTeamCalls);
            Assert.Equal("team-2", vm.SelectedTeamId);

            Dispatcher.UIThread.RunJobs();
            Assert.Equal(1, wallet.SelectTeamCalls);
        }
        finally
        {
            window.Close();
        }
    }

    private sealed class RecordingFileOpener : IFileOpener
    {
        public string? LastUrl { get; private set; }
        public void Open(string path) { }
        public void Reveal(string path) { }
        public bool OpenUrl(string url)
        {
            LastUrl = url;
            return true;
        }
    }

    private sealed class FakeWalletService : ICoWorkWalletService
    {
        private decimal _cash = 20.00m;
        private readonly decimal _gift = 5.50m;
        private string _selectedTeamId = "team-1";
        private bool _paid;

        public event EventHandler? Changed;
        public bool IsSignedIn => true;
        public string? AccountId => "acc-1";
        public bool IsBound => true;
        public CoWorkIntegrationStatus? Status { get; private set; }
        public IReadOnlyList<CoWorkTeamInfo> Teams { get; private set; } = [];
        public CoWorkRechargeOptionsInfo? CachedRechargeOptions { get; private set; }

        public FakeWalletService() => Status = BuildStatus();

        public void MarkPaid() => _paid = true;
        public int SelectTeamCalls { get; private set; }

        public string? GetBindPageUrl() => "https://octoterm.si/account?view=settings";

        public Task<CoWorkIntegrationStatus?> RefreshStatusAsync(bool autoSyncProviders = false, CancellationToken cancellationToken = default)
        {
            Status = BuildStatus();
            Teams =
            [
                new CoWorkTeamInfo("team-1", "Personal", "Personal", "Owner", 1, true),
                new CoWorkTeamInfo("team-2", "Team Pro", "Team", "Admin", 4, false),
            ];
            Changed?.Invoke(this, EventArgs.Empty);
            return Task.FromResult<CoWorkIntegrationStatus?>(Status);
        }

        public async Task<(bool Succeeded, string? Error)> SelectTeamAsync(string teamId, CancellationToken cancellationToken = default)
        {
            SelectTeamCalls++;
            _selectedTeamId = teamId;
            await RefreshStatusAsync(cancellationToken: cancellationToken);
            return (true, null);
        }

        public Task<CoWorkRechargeOptionsResult> GetRechargeOptionsAsync(CancellationToken cancellationToken = default)
        {
            CachedRechargeOptions = new CoWorkRechargeOptionsInfo("USD", [10m, 20m, 50m, 100m], true, true, null, [new CoWorkPayCurrencyInfo("HKD", 7.8m)]);
            return Task.FromResult(new CoWorkRechargeOptionsResult(true, CachedRechargeOptions, null));
        }

        public Task<CoWorkRechargeCheckoutResult> CreateRechargeCheckoutAsync(decimal amount, string? currency = null, CancellationToken cancellationToken = default) =>
            Task.FromResult(new CoWorkRechargeCheckoutResult(
                true,
                new CoWorkRechargeCheckoutInfo("RC-DESK-1", "https://checkout.stripe.com/c/pay/RC-DESK-1", amount, "USD", currency ?? "USD", currency == "HKD" ? amount * 7.8m : null, DateTimeOffset.UtcNow.AddMinutes(30)),
                null));

        public Task<CoWorkRechargeOrderResult> GetRechargeOrderAsync(string orderNo, CancellationToken cancellationToken = default)
        {
            if (_paid)
            {
                _cash = 70.00m;
            }

            return Task.FromResult(new CoWorkRechargeOrderResult(
                true,
                new CoWorkRechargeOrderInfo(orderNo, _paid ? "Completed" : "Pending", 50m, 50m, 0m, "USD", "HKD", 390m, _paid ? DateTimeOffset.UtcNow : null, _paid ? DateTimeOffset.UtcNow : null, DateTimeOffset.UtcNow.AddMinutes(30)),
                null));
        }

        private CoWorkIntegrationStatus BuildStatus() => new(
            Enabled: true,
            Bound: true,
            Status: "active",
            CoWorkUserId: "cw-1",
            CoWorkEmail: "ada@example.com",
            CoWorkDisplayName: "Ada",
            SelectedTeamId: _selectedTeamId,
            SelectedTeamName: _selectedTeamId == "team-2" ? "Team Pro" : "Personal",
            TeamRole: _selectedTeamId == "team-2" ? "Admin" : "Owner",
            Wallet: new CoWorkWalletInfo("USD", _cash + _gift, _cash, _gift, 0m, 12.00m),
            GatewayBaseUrl: "https://nextco.work",
            BindUrl: "https://octoterm.si/account?view=settings",
            BoundAt: DateTimeOffset.UtcNow.AddDays(-3),
            Error: null);
    }
}
