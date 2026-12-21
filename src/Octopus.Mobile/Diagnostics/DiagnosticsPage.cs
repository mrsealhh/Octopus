using AwA.Arc;
using AwA.Arc.Mobile;
using AwAUI.UI;
using Octopus.Mobile.Hosts;
using Octopus.Mobile.Localization;
using Octopus.Mobile.Platform;
using Octopus.Mobile.Shell;
using Octopus.Mobile.Workspace;
using MobileButtonVariant = AwA.Arc.Mobile.ButtonVariant;

namespace Octopus.Mobile.Diagnostics;

/// <summary>
/// Runtime diagnostics page displaying app/platform info, account &amp; relay state, paired host link/latency
/// telemetry, active session &amp; outbox counters, crash log summaries, and recent sanitized runtime logs,
/// with Refresh, Copy Report, Export Report, and Clear Logs actions.
/// </summary>
public sealed class DiagnosticsPage : Component
{
    private MobileDiagnosticsSnapshot? _snapshot;
    private string? _lastReportText;
    private string? _lastExportPath;
    private string? _statusMessage;
    private bool _isLoading;
    private CancellationTokenSource? _lifecycleCts;

    public MobileDiagnosticsService? Diagnostics { get; set; }
    public IRemoteWorkspace? Workspace { get; set; }
    public IAccountSession? Account { get; set; }
    public INavigator? Navigator { get; set; }
    public MobileSafeAreaState? SafeArea { get; set; }
    public string? DataDirectory { get; set; }
    public string? ExportDirectory { get; set; }
    public Func<string, Task<bool>>? CopyToClipboardAsync { get; set; }

    public MobileDiagnosticsSnapshot? Snapshot => _snapshot;
    public string? LastReportText => _lastReportText;
    public string? LastExportPath => _lastExportPath;
    public string? StatusMessage => _statusMessage;
    public bool IsLoading => _isLoading;

    private MobileDiagnosticsService Service => Diagnostics ?? MobileHost.Diagnostics;

    protected override void OnMount()
    {
        _lifecycleCts = new CancellationTokenSource();
        Service.Changed += OnChanged;
        MobileLangResources.LanguageChanged += OnLanguageChanged;
        SafeArea?.SafeAreaChanged += OnSafeAreaChanged;
        _ = RefreshAsync(_lifecycleCts.Token);
    }

    protected override void OnUnmount()
    {
        Service.Changed -= OnChanged;
        MobileLangResources.LanguageChanged -= OnLanguageChanged;
        SafeArea?.SafeAreaChanged -= OnSafeAreaChanged;
        if (_lifecycleCts is not null)
        {
            try { _lifecycleCts.Cancel(); }
            catch (ObjectDisposedException) { }
            _lifecycleCts.Dispose();
            _lifecycleCts = null;
        }
    }

    private void OnChanged() => MobileUiDispatcher.Post(() => { if (IsMounted) Invalidate(); });
    private void OnLanguageChanged(object? sender, string language) { if (IsMounted) Invalidate(); }
    private void OnSafeAreaChanged(AwAUI.Platform.Thickness _) { if (IsMounted) Invalidate(); }

    public async Task<MobileDiagnosticsSnapshot> RefreshAsync(CancellationToken cancellationToken = default)
    {
        _isLoading = true;
        if (IsMounted) Invalidate();

        try
        {
            var service = Service;
            var snapshot = await service.CollectSnapshotAsync(
                Workspace ?? MobileHost.Workspace,
                Account ?? MobileHost.Account,
                DataDirectory,
                cancellationToken).ConfigureAwait(false);
            var report = service.FormatReport(snapshot);

            _snapshot = snapshot;
            _lastReportText = report;
            MobileUiDispatcher.Post(() =>
            {
                _isLoading = false;
                if (IsMounted) Invalidate();
            });
            return snapshot;
        }
        finally
        {
            MobileUiDispatcher.Post(() =>
            {
                if (_isLoading)
                {
                    _isLoading = false;
                    if (IsMounted) Invalidate();
                }
            });
        }
    }

    public async Task<bool> CopyReportAsync(CancellationToken cancellationToken = default)
    {
        var snapshot = _snapshot ?? await RefreshAsync(cancellationToken).ConfigureAwait(false);
        var report = Service.FormatReport(snapshot);
        _lastReportText = report;

        var copied = false;
        try
        {
            if (CopyToClipboardAsync is not null)
            {
                copied = await CopyToClipboardAsync(report).ConfigureAwait(false);
            }
            else if (Root?.Input.Clipboard is { } clipboard)
            {
                await clipboard.SetTextAsync(report).ConfigureAwait(false);
                copied = true;
            }
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException)
        {
            copied = false;
        }

        var message = copied
            ? MobileLangResources.Get(MobileLangResourceKind.DiagnosticsCopied)
            : MobileLangResources.Get(MobileLangResourceKind.DiagnosticsCopyUnavailable);
        _statusMessage = message;
        MobileUiDispatcher.Post(() =>
        {
            if (IsMounted) Invalidate();
        });
        return copied;
    }

    public async Task<MobileDiagnosticsExportResult> ExportReportAsync(CancellationToken cancellationToken = default)
    {
        var snapshot = _snapshot ?? await RefreshAsync(cancellationToken).ConfigureAwait(false);
        var result = await Service.ExportReportAsync(snapshot, ExportDirectory, cancellationToken).ConfigureAwait(false);
        _lastReportText = result.ReportText;
        _lastExportPath = result.FilePath;
        _statusMessage = MobileLangResources.Format(
            MobileLangResourceKind.DiagnosticsExportCreated,
            [result.FileName, $"{result.SizeBytes} B"]);

        if (MobileHost.PlatformBridge is { ShareService: not null } bridge)
        {
            _ = bridge.ShareTextAsync(
                MobileLangResources.Get(MobileLangResourceKind.DiagnosticsShareTitle),
                result.ReportText);
        }

        MobileUiDispatcher.Post(() =>
        {
            if (IsMounted) Invalidate();
        });
        return result;
    }

    public void ClearLogs()
    {
        Service.ClearLogs();
        _statusMessage = MobileLangResources.Get(MobileLangResourceKind.DiagnosticsCleared);
        if (_snapshot is not null)
        {
            _snapshot = _snapshot with { RecentLogs = [] };
            _lastReportText = Service.FormatReport(_snapshot);
        }
        if (IsMounted) Invalidate();
    }

    protected override Node Build()
    {
        var snapshot = _snapshot;
        var children = new List<Node>();

        if (!string.IsNullOrWhiteSpace(_statusMessage))
        {
            var toast = new Div
            {
                Class = "mob-card",
                Children = [new Text(_statusMessage) { Class = "mob-pill mob-pill-success" }],
            };
            toast.Attributes["data-testid"] = "diagnostics-status-toast";
            children.Add(toast);
        }

        // 1. Overview card
        var overviewCard = new Div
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
                                new Text(MobileLangResources.Get(MobileLangResourceKind.DiagnosticsOverviewTitle)) { Class = "mob-card-title" },
                                new Text(snapshot is null
                                    ? "Collecting diagnostics..."
                                    : $"v{snapshot.AppVersion} · {snapshot.Platform}")
                                {
                                    Class = "mob-card-muted",
                                },
                            ],
                        },
                        new Span
                        {
                            Class = snapshot?.IsSignedIn == true ? "mob-pill mob-pill-success" : "mob-pill",
                            Children = [new Text(snapshot?.IsSignedIn == true ? "Relay" : "Local")],
                        },
                    ],
                },
                new Div
                {
                    Class = "mob-grid-2col",
                    Children =
                    [
                        BuildStatTile("Sessions", snapshot?.ActiveSessionCount.ToString() ?? "--"),
                        BuildStatTile("Approvals", snapshot?.PendingApprovalCount.ToString() ?? "--"),
                        BuildStatTile("Outbox", snapshot?.PendingOutboxCount.ToString() ?? "--"),
                        BuildStatTile("Logs", snapshot?.RecentLogs.Count.ToString() ?? "--"),
                    ],
                },
                new Text($"Relay: {snapshot?.RelayServerUrl ?? "(none)"} · Account: {snapshot?.AccountDisplayName ?? "--"}")
                {
                    Class = "mob-card-muted",
                },
            ],
        };
        overviewCard.Attributes["data-testid"] = "diagnostics-overview";
        children.Add(overviewCard);

        // 2. Action buttons
        var actionsWrap = new Div
        {
            Class = "mob-col",
            Children =
            [
                ActivityTabView.BuildTwoColumnActionButtons(
                    leftId: "diagnostics-copy-btn",
                    leftLabel: MobileLangResources.Get(MobileLangResourceKind.DiagnosticsCopySummary),
                    leftVariant: MobileButtonVariant.Filled,
                    leftDestructive: false,
                    leftClick: () => { _ = CopyReportAsync(); },
                    rightId: "diagnostics-export-btn",
                    rightLabel: MobileLangResources.Get(MobileLangResourceKind.DiagnosticsExportZip),
                    rightVariant: MobileButtonVariant.Tinted,
                    rightDestructive: false,
                    rightClick: () => { _ = ExportReportAsync(); }),
                ActivityTabView.BuildTwoColumnActionButtons(
                    leftId: "diagnostics-refresh-btn",
                    leftLabel: MobileLangResources.Get(MobileLangResourceKind.Refresh),
                    leftVariant: MobileButtonVariant.Tinted,
                    leftDestructive: false,
                    leftClick: () => { _ = RefreshAsync(); },
                    rightId: "diagnostics-clear-btn",
                    rightLabel: MobileLangResources.Get(MobileLangResourceKind.DiagnosticsClearLogs),
                    rightVariant: MobileButtonVariant.Tinted,
                    rightDestructive: true,
                    rightClick: ClearLogs),
            ],
        };
        actionsWrap.Attributes["data-testid"] = "diagnostics-actions";
        children.Add(actionsWrap);

        // 3. Hosts & Latency
        var hostRows = new List<Node>();
        if (snapshot is { Hosts.Count: > 0 })
        {
            foreach (var host in snapshot.Hosts)
            {
                var latencyText = host.LatencyMs is { } ms ? $"{ms} ms" : (host.IsOnline ? "OK" : "Offline");
                hostRows.Add(new ListCell
                {
                    Title = host.Name,
                    Subtitle = $"{host.Link} · {host.ProjectCount} projects · {host.SessionCount} sessions",
                    Value = latencyText,
                    Icon = ArcIcons.Monitor,
                });
            }
        }
        else
        {
            hostRows.Add(new ListCell
            {
                Title = "No hosts recorded",
                Subtitle = "Pair a desktop or sign in to inspect host diagnostics.",
                Icon = ArcIcons.Monitor,
            });
        }

        var hostsWrap = new Div
        {
            Style = "width:100%;",
            Children =
            [
                new ListGroup
                {
                    Header = MobileLangResources.Get(MobileLangResourceKind.TabHosts),
                    Inset = true,
                    Children = [.. hostRows],
                },
            ],
        };
        hostsWrap.Attributes["data-testid"] = "diagnostics-hosts";
        children.Add(hostsWrap);

        // 4. Crash Log Summaries
        var crashNodes = new List<Node>();
        if (snapshot is { CrashLogSummaries.Count: > 0 })
        {
            foreach (var crash in snapshot.CrashLogSummaries)
            {
                crashNodes.Add(new Text(crash) { Class = "mob-code-view" });
            }
        }
        else
        {
            crashNodes.Add(new Text(MobileLangResources.Get(MobileLangResourceKind.DiagnosticsEmpty)) { Class = "mob-card-muted" });
        }

        var crashCard = new Div
        {
            Class = "mob-card",
            Children =
            [
                new Text(MobileLangResources.Get(MobileLangResourceKind.DiagnosticsSectionRecords)) { Class = "mob-card-title" },
                .. crashNodes,
            ],
        };
        crashCard.Attributes["data-testid"] = "diagnostics-crashes";
        children.Add(crashCard);

        // 5. Recent Runtime Logs
        var logText = snapshot is { RecentLogs.Count: > 0 }
            ? string.Join('\n', snapshot.RecentLogs.Select(static l => l.FormatLine()))
            : "(no runtime log entries)";
        var logsCard = new Div
        {
            Class = "mob-card",
            Children =
            [
                new Text(MobileLangResources.Get(MobileLangResourceKind.DiagnosticsRuntimeLogTitle)) { Class = "mob-card-title" },
                new Text(logText) { Class = "mob-code-view" },
            ],
        };
        logsCard.Attributes["data-testid"] = "diagnostics-logs";
        children.Add(logsCard);

        var body = new Div { Class = "mob-body", Children = [.. children] };
        body.Attributes["data-testid"] = "diagnostics-page";

        return new Page
        {
            Title = MobileLangResources.Get(MobileLangResourceKind.DiagnosticsTitle),
            SafeAreaTop = SafeArea?.Top ?? 0,
            SafeAreaBottom = SafeArea?.Bottom ?? 0,
            Scrollable = true,
            Header = new Navbar
            {
                Title = MobileLangResources.Get(MobileLangResourceKind.DiagnosticsTitle),
                ShowBackButton = true,
                BackLabel = MobileLangResources.Get(MobileLangResourceKind.Back),
                OnBack = () => Navigator?.Back(),
                Trailing = new IconButton
                {
                    Icon = ArcIcons.RefreshCw,
                    Variant = IconButtonVariant.Tinted,
                    AriaLabel = MobileLangResources.Get(MobileLangResourceKind.Refresh),
                    OnClick = ev => { _ = RefreshAsync(); },
                },
            },
            Children = [body],
        };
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
}
