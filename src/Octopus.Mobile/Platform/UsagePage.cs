using System.Globalization;
using AwA.Arc;
using AwA.Arc.Mobile;
using AwAUI.UI;
using Octopus.Mobile.Common;
using Octopus.Mobile.Localization;
using Octopus.Mobile.Shell;
using Octopus.Mobile.Workspace;

namespace Octopus.Mobile.Platform;

/// <summary>
/// Remote multi-agent Usage &amp; Quota page fetching live snapshots via <see cref="IRemoteWorkspace.GetUsageSummaryAsync"/>.
/// </summary>
public sealed class UsagePage : Component
{
    private RemoteHost? _selectedHost;
    private RemoteUsageSummary? _summary;
    private bool _isLoading;
    private string? _errorText;

    public RemoteHost? Host { get; set; }
    public IRemoteWorkspace? Workspace { get; set; }
    public INavigator? Navigator { get; set; }
    public MobileSafeAreaState? SafeArea { get; set; }

    public RemoteUsageSummary? Summary => _summary;
    public bool IsLoading => _isLoading;
    public string? ErrorText => _errorText;

    protected override void OnMount()
    {
        var workspace = Workspace ?? MobileHost.Workspace;
        _selectedHost = Host ?? workspace.Hosts.FirstOrDefault(static h => h.IsPaired && h.IsOnline);
        SafeArea?.SafeAreaChanged += OnSafeAreaChanged;
        _ = RefreshAsync(forceRefresh: false);
    }

    protected override void OnUnmount()
    {
        SafeArea?.SafeAreaChanged -= OnSafeAreaChanged;
    }

    private void OnSafeAreaChanged(AwAUI.Platform.Thickness _) { if (IsMounted) Invalidate(); }

    public async Task RefreshAsync(bool forceRefresh = false, CancellationToken cancellationToken = default)
    {
        var workspace = Workspace ?? MobileHost.Workspace;
        var host = _selectedHost ?? Host ?? workspace.Hosts.FirstOrDefault(static h => h.IsPaired && h.IsOnline);
        if (host is null)
        {
            MobileUiDispatcher.Post(() =>
            {
                _summary = null;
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
            var summary = await workspace.GetUsageSummaryAsync(host, forceRefresh, cancellationToken).ConfigureAwait(false);
            MobileUiDispatcher.Post(() =>
            {
                _summary = summary;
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

    protected override Node Build()
    {
        var workspace = Workspace ?? MobileHost.Workspace;
        var host = _selectedHost ?? Host ?? workspace.Hosts.FirstOrDefault(static h => h.IsPaired && h.IsOnline);
        var children = new List<Node>();

        if (!string.IsNullOrWhiteSpace(_errorText))
        {
            children.Add(new Div
            {
                Class = "mob-card",
                Children = [new Text(_errorText) { Class = "mob-pill mob-pill-danger" }],
            });
        }

        if (host is null)
        {
            children.Add(new Div
            {
                Class = "mob-card",
                Children = [new Text(MobileLangResources.Get(MobileLangResourceKind.UsageNoHost)) { Class = "mob-card-muted" }],
            });
        }
        else if (_isLoading && _summary is null)
        {
            children.Add(new Div
            {
                Class = "mob-card",
                Children = [new Text(MobileLangResources.Get(MobileLangResourceKind.UsageLoading)) { Class = "mob-card-muted" }],
            });
        }
        else if (_summary is null || (_summary.Agents.Count == 0 && _summary.Accounts.Count == 0))
        {
            children.Add(new Div
            {
                Class = "mob-card",
                Children = [new Text(MobileLangResources.Get(MobileLangResourceKind.UsageEmpty)) { Class = "mob-card-muted" }],
            });
        }
        else
        {
            foreach (var agent in _summary.Agents)
            {
                children.Add(BuildAgentUsageCard(agent));
            }

            if (_summary.Accounts.Count > 0)
            {
                var accountRows = new List<Node>();
                foreach (var account in _summary.Accounts)
                {
                    accountRows.Add(new ListCell
                    {
                        Title = account.Label,
                        Subtitle = $"{account.AgentId} · {account.Identity ?? account.Origin}",
                        Value = account.PlanTier ?? (account.IsActive ? MobileLangResources.Get(MobileLangResourceKind.UsageActiveBadge) : string.Empty),
                    });
                }

                children.Add(new ListGroup
                {
                    Header = MobileLangResources.Get(MobileLangResourceKind.UsageAccountsHeader),
                    Inset = true,
                    Children = [.. accountRows],
                });
            }
        }

        var body = new Div { Class = "mob-body", Children = [.. children] };
        body.Attributes["data-testid"] = "usage-page-body";

        return new Page
        {
            Title = MobileLangResources.Get(MobileLangResourceKind.UsageTitle),
            SafeAreaTop = SafeArea?.Top ?? 0,
            SafeAreaBottom = SafeArea?.Bottom ?? 0,
            Scrollable = true,
            Header = new Navbar
            {
                Title = MobileLangResources.Get(MobileLangResourceKind.UsageTitle),
                Subtitle = host?.Name,
                ShowBackButton = true,
                BackLabel = MobileLangResources.Get(MobileLangResourceKind.Back),
                OnBack = () => Navigator?.Back(),
                Trailing = new IconButton
                {
                    Icon = ArcIcons.RefreshCw,
                    Variant = IconButtonVariant.Tinted,
                    AriaLabel = MobileLangResources.Get(MobileLangResourceKind.UsageRefresh),
                    OnClick = ev => { _ = RefreshAsync(forceRefresh: true); },
                },
            },
            Children = [body],
        };
    }

    private static Node BuildAgentUsageCard(RemoteAgentUsageCard card)
    {
        var items = new List<Node>
        {
            new Div
            {
                Class = "mob-row",
                Children =
                [
                    MobileAssets.BuildAgentBadge(card.AgentId, card.AgentName, size: 32),
                    new Div
                    {
                        Class = "mob-col",
                        Children =
                        [
                            new Text(card.AgentName) { Class = "mob-card-title" },
                            new Text(string.Join(" · ", new[] { card.Plan, card.Account, card.SessionModel }.Where(static s => !string.IsNullOrWhiteSpace(s))))
                            {
                                Class = "mob-card-muted",
                            },
                        ],
                    },
                    card.IsStale
                        ? new Span { Class = "mob-pill mob-pill-warning", Children = [new Text(MobileLangResources.Get(MobileLangResourceKind.UsageStaleBadge))] }
                        : new Span { Class = "mob-pill mob-pill-success", Children = [new Text(MobileLangResources.Get(MobileLangResourceKind.UsageActiveBadge))] },
                ],
            },
        };

        var statTiles = new List<Node>();
        if (card.SessionCostUsd is { } cost)
        {
            statTiles.Add(new Div
            {
                Class = "mob-stat-tile",
                Children =
                [
                    new Text(MobileLangResources.Get(MobileLangResourceKind.UsageSessionCost)) { Class = "mob-card-muted" },
                    new Text($"${cost.ToString("0.00", CultureInfo.InvariantCulture)}") { Class = "mob-card-title" },
                ],
            });
        }
        if (card.ContextPercent is { } ctx)
        {
            statTiles.Add(new Div
            {
                Class = "mob-stat-tile",
                Children =
                [
                    new Text(MobileLangResources.Get(MobileLangResourceKind.UsageContextUsed)) { Class = "mob-card-muted" },
                    new Text($"{ctx:0.#}%") { Class = "mob-card-title" },
                ],
            });
        }
        if (card.CreditsUnlimited || !string.IsNullOrWhiteSpace(card.CreditsBalance))
        {
            statTiles.Add(new Div
            {
                Class = "mob-stat-tile",
                Children =
                [
                    new Text(MobileLangResources.Get(MobileLangResourceKind.UsageCreditsLabel)) { Class = "mob-card-muted" },
                    new Text(card.CreditsUnlimited ? "Unlimited" : card.CreditsBalance!) { Class = "mob-card-title" },
                ],
            });
        }
        if (statTiles.Count > 0)
        {
            items.Add(new Div { Class = "mob-grid-2col", Children = [.. statTiles] });
        }

        foreach (var window in card.Windows)
        {
            var clamped = Math.Clamp(window.UsedPercent, 0, 100);
            var fillClass = clamped >= 90
                ? "mob-progress-fill mob-progress-fill-danger"
                : clamped >= 75
                    ? "mob-progress-fill mob-progress-fill-warn"
                    : "mob-progress-fill";
            var labelText = string.IsNullOrWhiteSpace(window.Tag) ? window.Label : $"{window.Label} · {window.Tag}";
            items.Add(new Div
            {
                Class = "mob-col",
                Children =
                [
                    new Div
                    {
                        Class = "mob-row",
                        Children =
                        [
                            new Div { Class = "mob-col", Children = [new Text(labelText) { Class = "mob-card-muted" }] },
                            new Text($"{clamped:0.#}%") { Class = "mob-card-muted" },
                        ],
                    },
                    new Div
                    {
                        Class = "mob-progress-track",
                        Children = [new Div { Class = fillClass, Style = $"width: {clamped:0.#}%;" }],
                    },
                ],
            });
        }

        if (!string.IsNullOrWhiteSpace(card.UnavailableReason))
        {
            items.Add(new Text(card.UnavailableHint ?? card.UnavailableReason) { Class = "mob-card-muted" });
        }

        var container = new Div { Class = "mob-card", Children = [.. items] };
        container.Attributes["data-testid"] = $"usage-agent-card-{card.AgentId}";
        return container;
    }
}
