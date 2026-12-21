using AwA.Arc;
using AwA.Arc.Mobile;
using AwAUI.UI;
using Octopus.Mobile.Localization;
using Octopus.Mobile.Shell;
using Octopus.Mobile.Workspace;
using Octopus.Remote.Protocol;
using MobileButton = AwA.Arc.Mobile.Button;
using MobileButtonVariant = AwA.Arc.Mobile.ButtonVariant;
using MobileSwitch = AwA.Arc.Mobile.Switch;

namespace Octopus.Mobile.Platform;

/// <summary>
/// Remote Desktop Settings Hub managing a paired Desktop host's Agents, Terminal, General,
/// and Workspace Cleanup preferences live via <see cref="IRemoteWorkspace.GetHostSettingsAsync"/>
/// and <see cref="IRemoteWorkspace.UpdateHostSettingsAsync"/>.
/// </summary>
public sealed class DesktopSettingsPage : Component
{
    private RemoteHost? _selectedHost;
    private RemoteHostSettings? _settings;
    private bool _isLoading;
    private bool _isCleaning;
    private string? _statusText;
    private string? _errorText;

    public RemoteHost? Host { get; set; }
    public IRemoteWorkspace? Workspace { get; set; }
    public INavigator? Navigator { get; set; }
    public MobileSafeAreaState? SafeArea { get; set; }

    public RemoteHostSettings? Settings => _settings;
    public string? StatusText => _statusText;
    public string? ErrorText => _errorText;

    protected override void OnMount()
    {
        var workspace = Workspace ?? MobileHost.Workspace;
        _selectedHost = Host ?? workspace.Hosts.FirstOrDefault(static h => h.IsPaired && h.IsOnline);
        SafeArea?.SafeAreaChanged += OnSafeAreaChanged;
        _ = LoadAsync();
    }

    protected override void OnUnmount()
    {
        SafeArea?.SafeAreaChanged -= OnSafeAreaChanged;
    }

    private void OnSafeAreaChanged(AwAUI.Platform.Thickness _) { if (IsMounted) Invalidate(); }

    public async Task LoadAsync(CancellationToken cancellationToken = default)
    {
        var workspace = Workspace ?? MobileHost.Workspace;
        var host = _selectedHost ?? Host ?? workspace.Hosts.FirstOrDefault(static h => h.IsPaired && h.IsOnline);
        if (host is null)
        {
            MobileUiDispatcher.Post(() =>
            {
                _settings = null;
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
            var settings = await workspace.GetHostSettingsAsync(host, cancellationToken).ConfigureAwait(false);
            MobileUiDispatcher.Post(() =>
            {
                _settings = settings;
                _isLoading = false;
                if (IsMounted) Invalidate();
            });
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or TimeoutException or NotSupportedException)
        {
            MobileUiDispatcher.Post(() =>
            {
                _errorText = ex.Message;
                _isLoading = false;
                if (IsMounted) Invalidate();
            });
        }
    }

    public async Task UpdateAsync(UpdateHostSettingsMessage update, CancellationToken cancellationToken = default)
    {
        var host = _selectedHost ?? Host;
        if (host is null) return;
        var workspace = Workspace ?? MobileHost.Workspace;

        try
        {
            var updated = await workspace.UpdateHostSettingsAsync(host, update, cancellationToken).ConfigureAwait(false);
            MobileUiDispatcher.Post(() =>
            {
                _settings = updated;
                _statusText = MobileLangResources.Get(MobileLangResourceKind.DesktopSettingsSavedToast);
                _errorText = null;
                if (IsMounted) Invalidate();
            });
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or TimeoutException or NotSupportedException)
        {
            MobileUiDispatcher.Post(() =>
            {
                _errorText = ex.Message;
                if (IsMounted) Invalidate();
            });
        }
    }

    public async Task RunCleanupAsync(CancellationToken cancellationToken = default)
    {
        var host = _selectedHost ?? Host;
        if (host is null || _isCleaning) return;
        var workspace = Workspace ?? MobileHost.Workspace;

        _isCleaning = true;
        if (IsMounted) Invalidate();

        try
        {
            var result = await workspace.RunWorkspaceCleanupAsync(host, cancellationToken).ConfigureAwait(false);
            var refreshed = await workspace.GetHostSettingsAsync(host, cancellationToken).ConfigureAwait(false);
            MobileUiDispatcher.Post(() =>
            {
                _settings = refreshed;
                _statusText = result.Summary;
                _isCleaning = false;
                _errorText = null;
                if (IsMounted) Invalidate();
            });
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or TimeoutException)
        {
            MobileUiDispatcher.Post(() =>
            {
                _errorText = ex.Message;
                _isCleaning = false;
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
            children.Add(new Div { Class = "mob-card", Children = [new Text(_errorText) { Class = "mob-pill mob-pill-danger" }] });
        }
        if (!string.IsNullOrWhiteSpace(_statusText))
        {
            children.Add(new Div { Class = "mob-card", Children = [new Text(_statusText) { Class = "mob-pill mob-pill-success" }] });
        }

        if (host is null)
        {
            children.Add(new Div
            {
                Class = "mob-card",
                Children = [new Text(MobileLangResources.Get(MobileLangResourceKind.DesktopSettingsNoHost)) { Class = "mob-card-muted" }],
            });
        }
        else if (_isLoading && _settings is null)
        {
            children.Add(new Div
            {
                Class = "mob-card",
                Children = [new Text(MobileLangResources.Get(MobileLangResourceKind.DesktopSettingsLoading)) { Class = "mob-card-muted" }],
            });
        }
        else if (_settings is { } s)
        {
            // 1. Agents & Collab
            var agentRows = new List<Node>
            {
                new ListCell
                {
                    Title = MobileLangResources.Get(MobileLangResourceKind.DesktopSettingsDefaultSurface),
                    Children =
                    [
                        new Segmented
                        {
                            Value = string.Equals(s.DefaultSurface, "terminal", StringComparison.OrdinalIgnoreCase) ? "terminal" : "gui",
                            FullWidth = true,
                            ValueChanged = v => { _ = UpdateAsync(new UpdateHostSettingsMessage { DefaultSurface = v }); },
                            Items =
                            [
                                new SegmentedItem("gui", MobileLangResources.Get(MobileLangResourceKind.DesktopSettingsSurfaceGui)),
                                new SegmentedItem("terminal", MobileLangResources.Get(MobileLangResourceKind.DesktopSettingsSurfaceTerminal)),
                            ],
                        },
                    ],
                },
                new ListCell
                {
                    Title = MobileLangResources.Get(MobileLangResourceKind.DesktopSettingsSystemProxy),
                    Trailing = new MobileSwitch
                    {
                        Checked = s.UseSystemProxy,
                        CheckedChanged = v => { _ = UpdateAsync(new UpdateHostSettingsMessage { UseSystemProxy = v }); },
                    },
                },
                new ListCell
                {
                    Title = MobileLangResources.Get(MobileLangResourceKind.DesktopSettingsCollab),
                    Trailing = new MobileSwitch
                    {
                        Checked = s.CollabEnabled,
                        CheckedChanged = v => { _ = UpdateAsync(new UpdateHostSettingsMessage { CollabEnabled = v }); },
                    },
                },
                new ListCell
                {
                    Title = MobileLangResources.Get(MobileLangResourceKind.DesktopSettingsCollabRemote),
                    Trailing = new MobileSwitch
                    {
                        Checked = s.AllowRemoteHosts,
                        CheckedChanged = v => { _ = UpdateAsync(new UpdateHostSettingsMessage { AllowRemoteHosts = v }); },
                    },
                },
            };

            foreach (var agent in s.Agents)
            {
                var captured = agent;
                var subtitle = captured.Installed
                    ? string.Join(" · ", new[] { captured.Version is not null ? $"v{captured.Version}" : null, captured.DefaultModel }.Where(static x => !string.IsNullOrWhiteSpace(x)))
                    : MobileLangResources.Get(MobileLangResourceKind.DesktopSettingsNotInstalled);
                agentRows.Add(new ListCell
                {
                    Title = captured.Name,
                    Subtitle = subtitle,
                    Trailing = new MobileSwitch
                    {
                        Checked = captured.Enabled,
                        CheckedChanged = v => { _ = UpdateAsync(new UpdateHostSettingsMessage { ToggleAgentId = captured.Id, ToggleAgentEnabled = v }); },
                    },
                });
            }

            children.Add(new ListGroup
            {
                Header = MobileLangResources.Get(MobileLangResourceKind.DesktopSettingsSectionAgents),
                Inset = true,
                Children = [.. agentRows],
            });

            // 2. General & Terminal
            children.Add(new ListGroup
            {
                Header = MobileLangResources.Get(MobileLangResourceKind.DesktopSettingsSectionGeneral),
                Inset = true,
                Children =
                [
                    new ListCell
                    {
                        Title = MobileLangResources.Get(MobileLangResourceKind.DesktopSettingsLaunchAtLogin),
                        Trailing = new MobileSwitch
                        {
                            Checked = s.LaunchAtLogin,
                            CheckedChanged = v => { _ = UpdateAsync(new UpdateHostSettingsMessage { LaunchAtLogin = v }); },
                        },
                    },
                    new ListCell
                    {
                        Title = MobileLangResources.Get(MobileLangResourceKind.DesktopSettingsCloseToTray),
                        Trailing = new MobileSwitch
                        {
                            Checked = s.CloseToTray,
                            CheckedChanged = v => { _ = UpdateAsync(new UpdateHostSettingsMessage { CloseToTray = v }); },
                        },
                    },
                    new ListCell
                    {
                        Title = MobileLangResources.Get(MobileLangResourceKind.DesktopSettingsTerminalFont),
                        Children =
                        [
                            new TouchSlider
                            {
                                Label = MobileLangResources.Get(MobileLangResourceKind.DesktopSettingsTerminalFont),
                                Min = 9,
                                Max = 22,
                                Step = 1,
                                Value = s.TerminalFontSize,
                                ShowValue = true,
                                ValueChanged = v => { _ = UpdateAsync(new UpdateHostSettingsMessage { TerminalFontSize = v }); },
                            },
                        ],
                    },
                    new ListCell
                    {
                        Title = MobileLangResources.Get(MobileLangResourceKind.DesktopSettingsRestoreItems),
                        Trailing = new MobileSwitch
                        {
                            Checked = s.RestoreItemsOnStartup,
                            CheckedChanged = v => { _ = UpdateAsync(new UpdateHostSettingsMessage { RestoreItemsOnStartup = v }); },
                        },
                    },
                    new ListCell
                    {
                        Title = MobileLangResources.Get(MobileLangResourceKind.DesktopSettingsResumeAgents),
                        Trailing = new MobileSwitch
                        {
                            Checked = s.ResumeAgentsOnRestart,
                            CheckedChanged = v => { _ = UpdateAsync(new UpdateHostSettingsMessage { ResumeAgentsOnRestart = v }); },
                        },
                    },
                    new ListCell
                    {
                        Title = MobileLangResources.Get(MobileLangResourceKind.DesktopSettingsConfirmPaste),
                        Trailing = new MobileSwitch
                        {
                            Checked = s.ConfirmMultilinePaste,
                            CheckedChanged = v => { _ = UpdateAsync(new UpdateHostSettingsMessage { ConfirmMultilinePaste = v }); },
                        },
                    },
                ],
            });

            // 3. Workspace Cleanup
            var candidateText = MobileLangResources.Format(MobileLangResourceKind.DesktopSettingsCleanupCandidates, s.CleanupCandidateCount);
            children.Add(new ListGroup
            {
                Header = MobileLangResources.Get(MobileLangResourceKind.DesktopSettingsSectionCleanup),
                Inset = true,
                Children =
                [
                    new ListCell
                    {
                        Title = MobileLangResources.Get(MobileLangResourceKind.DesktopSettingsCleanupMerged),
                        Trailing = new MobileSwitch
                        {
                            Checked = s.CleanupDeleteMerged,
                            CheckedChanged = v => { _ = UpdateAsync(new UpdateHostSettingsMessage { CleanupDeleteMerged = v }); },
                        },
                    },
                    new ListCell
                    {
                        Title = MobileLangResources.Get(MobileLangResourceKind.DesktopSettingsCleanupUnchanged),
                        Trailing = new MobileSwitch
                        {
                            Checked = s.CleanupDeleteUnchanged,
                            CheckedChanged = v => { _ = UpdateAsync(new UpdateHostSettingsMessage { CleanupDeleteUnchanged = v }); },
                        },
                    },
                    new ListCell
                    {
                        Title = MobileLangResources.Get(MobileLangResourceKind.DesktopSettingsCleanupInactive),
                        Trailing = new MobileSwitch
                        {
                            Checked = s.CleanupDeleteInactive,
                            CheckedChanged = v => { _ = UpdateAsync(new UpdateHostSettingsMessage { CleanupDeleteInactive = v }); },
                        },
                    },
                    new ListCell
                    {
                        Title = candidateText,
                        Subtitle = s.CleanupLastSummary,
                        Trailing = new MobileButton
                        {
                            Label = MobileLangResources.Get(MobileLangResourceKind.DesktopSettingsCleanupRunNow),
                            Variant = MobileButtonVariant.Tinted,
                            Disabled = _isCleaning,
                            IsLoading = _isCleaning,
                            OnClick = ev => { _ = RunCleanupAsync(); },
                        },
                    },
                ],
            });
        }

        var body = new Div { Class = "mob-body", Children = [.. children] };
        body.Attributes["data-testid"] = "desktop-settings-page-body";

        return new Page
        {
            Title = MobileLangResources.Get(MobileLangResourceKind.DesktopSettingsTitle),
            SafeAreaTop = SafeArea?.Top ?? 0,
            SafeAreaBottom = SafeArea?.Bottom ?? 0,
            Scrollable = true,
            Header = new Navbar
            {
                Title = MobileLangResources.Get(MobileLangResourceKind.DesktopSettingsTitle),
                Subtitle = host?.Name,
                ShowBackButton = true,
                BackLabel = MobileLangResources.Get(MobileLangResourceKind.Back),
                OnBack = () => Navigator?.Back(),
                Trailing = new IconButton
                {
                    Icon = ArcIcons.RefreshCw,
                    Variant = IconButtonVariant.Tinted,
                    AriaLabel = MobileLangResources.Get(MobileLangResourceKind.Refresh),
                    OnClick = ev => { _ = LoadAsync(); },
                },
            },
            Children = [body],
        };
    }
}
