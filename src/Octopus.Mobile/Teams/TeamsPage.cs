using AwA.Arc;
using AwA.Arc.Mobile;
using AwAUI.UI;
using Octopus.Mobile.Localization;
using Octopus.Mobile.Platform;
using Octopus.Mobile.Shell;
using Octopus.Mobile.Workspace;
using MobileButton = AwA.Arc.Mobile.Button;
using MobileButtonVariant = AwA.Arc.Mobile.ButtonVariant;

namespace Octopus.Mobile.Teams;

/// <summary>
/// Team spaces overview page: lists the signed-in user's teams with role, member &amp; machine counts,
/// switches the active team space (or Personal space), renders team machines with online/offline status
/// and tags, and opens team machines or shared team sessions.
/// </summary>
public sealed class TeamsPage : Component
{
    private IReadOnlyList<MobileTeamSpace> _teams = [];
    private IReadOnlyList<MobileTeamMachine> _machines = [];
    private IReadOnlyList<MobileTeamSession> _sessions = [];
    private string? _activeTeamId;
    private bool _isLoading;
    private string? _errorMessage;
    private CancellationTokenSource? _lifecycleCts;

    public IRemoteWorkspace? Workspace { get; set; }
    public IAccountSession? Account { get; set; }
    public INavigator? Navigator { get; set; }
    public MobileSafeAreaState? SafeArea { get; set; }

    public IReadOnlyList<MobileTeamSpace> Teams => _teams;
    public string? ActiveTeamId => _activeTeamId;
    public IReadOnlyList<MobileTeamMachine> Machines => _machines;
    public IReadOnlyList<MobileTeamSession> Sessions => _sessions;
    public bool IsLoading => _isLoading;
    public string? ErrorMessage => _errorMessage;

    protected override void OnMount()
    {
        _lifecycleCts = new CancellationTokenSource();
        Workspace?.Changed += OnChanged;
        Account?.Changed += OnChanged;
        MobileLangResources.LanguageChanged += OnLanguageChanged;
        SafeArea?.SafeAreaChanged += OnSafeAreaChanged;
        _ = RefreshAsync(_lifecycleCts.Token);
    }

    protected override void OnUnmount()
    {
        Workspace?.Changed -= OnChanged;
        Account?.Changed -= OnChanged;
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

    public async Task RefreshAsync(CancellationToken cancellationToken = default)
    {
        var workspace = Workspace ?? MobileHost.Workspace;
        var account = Account ?? MobileHost.Account;

        _isLoading = true;
        _errorMessage = null;
        if (IsMounted) Invalidate();

        try
        {
            if (!account.IsSignedIn)
            {
                _teams = [];
                _machines = [];
                _sessions = [];
                _activeTeamId = null;
                return;
            }

            var teams = await workspace.ListTeamsAsync(cancellationToken).ConfigureAwait(false);
            var activeId = workspace.ActiveTeamId;
            if (string.IsNullOrWhiteSpace(activeId) && teams.Count > 0)
            {
                activeId = teams[0].Id;
                await workspace.SetActiveTeamAsync(activeId, cancellationToken).ConfigureAwait(false);
            }

            IReadOnlyList<MobileTeamMachine> machines = [];
            IReadOnlyList<MobileTeamSession> sessions = [];
            if (!string.IsNullOrWhiteSpace(activeId))
            {
                machines = await workspace.ListTeamMachinesAsync(activeId, cancellationToken).ConfigureAwait(false);
                sessions = await workspace.ListTeamSessionsAsync(activeId, cancellationToken).ConfigureAwait(false);
            }

            _teams = teams;
            _activeTeamId = activeId;
            _machines = machines;
            _sessions = sessions;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or TimeoutException)
        {
            _errorMessage = ex.Message;
        }
        finally
        {
            MobileUiDispatcher.Post(() =>
            {
                _isLoading = false;
                if (IsMounted) Invalidate();
            });
        }
    }

    public async Task SelectTeamAsync(string? teamId, CancellationToken cancellationToken = default)
    {
        var workspace = Workspace ?? MobileHost.Workspace;
        _isLoading = true;
        _errorMessage = null;
        if (IsMounted) Invalidate();

        try
        {
            await workspace.SetActiveTeamAsync(teamId, cancellationToken).ConfigureAwait(false);
            _activeTeamId = workspace.ActiveTeamId;
            if (!string.IsNullOrWhiteSpace(_activeTeamId))
            {
                _machines = await workspace.ListTeamMachinesAsync(_activeTeamId, cancellationToken).ConfigureAwait(false);
                _sessions = await workspace.ListTeamSessionsAsync(_activeTeamId, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                _machines = [];
                _sessions = [];
            }
            _teams = workspace.Teams.Count > 0 ? workspace.Teams : _teams;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or TimeoutException)
        {
            _errorMessage = ex.Message;
        }
        finally
        {
            MobileUiDispatcher.Post(() =>
            {
                _isLoading = false;
                if (IsMounted) Invalidate();
            });
        }
    }

    public async Task<RemoteHost?> OpenMachineAsync(MobileTeamMachine machine, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(machine);
        var workspace = Workspace ?? MobileHost.Workspace;
        _errorMessage = null;
        try
        {
            var host = await workspace.OpenTeamMachineAsync(machine, cancellationToken).ConfigureAwait(false);
            if (host is not null)
            {
                MobileUiDispatcher.Post(() => Navigator?.ShowHost(host));
            }
            return host;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return null;
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or TimeoutException)
        {
            _errorMessage = ex.Message;
            MobileUiDispatcher.Post(() => { if (IsMounted) Invalidate(); });
            return null;
        }
    }

    protected override Node Build()
    {
        var account = Account ?? MobileHost.Account;
        var children = new List<Node>();

        if (!string.IsNullOrWhiteSpace(_errorMessage))
        {
            children.Add(new Div
            {
                Class = "mob-card",
                Children = [new Text(_errorMessage) { Class = "mob-pill mob-pill-danger" }],
            });
        }

        if (!account.IsSignedIn)
        {
            var signInCard = new Div
            {
                Class = "mob-card",
                Children =
                [
                    new Text("Sign in to access Team spaces") { Class = "mob-card-title" },
                    new Text("Team machines, shared sessions, and role-scoped spaces require an Octopus account.") { Class = "mob-card-muted" },
                    new MobileButton
                    {
                        Label = MobileLangResources.Get(MobileLangResourceKind.SignInTitle),
                        Variant = MobileButtonVariant.Filled,
                        FullWidth = true,
                        Class = "mob-btn-stretch",
                        OnClick = _ => Navigator?.ShowSignIn(),
                    },
                ],
            };
            signInCard.Attributes["data-testid"] = "teams-signed-out";
            children.Add(signInCard);
        }
        else
        {
            // 1. Space switcher (Personal + Teams)
            var spaceRows = new List<Node>();
            var isPersonalActive = string.IsNullOrWhiteSpace(_activeTeamId);
            var personalRow = new ListItem
            {
                Title = "Personal Space",
                Description = "Your own paired computers & personal cloud",
                Icon = ArcIcons.User,
                Trailing = isPersonalActive
                    ? new Span { Class = "mob-pill mob-pill-accent", Children = [new Text("Active")] }
                    : null,
                OnClick = ev => { _ = SelectTeamAsync(null); },
            };
            var personalWrap = new Div { Style = "width:100%;", Children = [personalRow] };
            personalWrap.Attributes["data-testid"] = "team-space-personal";
            spaceRows.Add(personalWrap);

            foreach (var team in _teams)
            {
                var captured = team;
                var isSelected = string.Equals(captured.Id, _activeTeamId, StringComparison.Ordinal);
                var planSuffix = string.IsNullOrWhiteSpace(captured.Plan) ? string.Empty : $" · {captured.Plan}";
                var row = new ListItem
                {
                    Title = captured.Name,
                    Description = $"{captured.Role} · {captured.MemberCount} members · {captured.MachineCount} machines{planSuffix}",
                    Icon = ArcIcons.Users,
                    Trailing = isSelected
                        ? new Span { Class = "mob-pill mob-pill-accent", Children = [new Text("Active")] }
                        : new Span { Class = "mob-pill", Children = [new Text(captured.Role)] },
                    OnClick = ev => { _ = SelectTeamAsync(captured.Id); },
                };
                var rowWrap = new Div { Style = "width:100%;", Children = [row] };
                rowWrap.Attributes["data-testid"] = $"team-space-{captured.Id}";
                spaceRows.Add(rowWrap);
            }

            var spacesWrap = new Div
            {
                Style = "width:100%;",
                Children =
                [
                    new ListGroup
                    {
                        Header = "Team Spaces",
                        Inset = true,
                        Children = [.. spaceRows],
                    },
                ],
            };
            spacesWrap.Attributes["data-testid"] = "teams-space-list";
            children.Add(spacesWrap);

            // 2. Active team machines
            if (!string.IsNullOrWhiteSpace(_activeTeamId))
            {
                var activeTeam = _teams.FirstOrDefault(t => string.Equals(t.Id, _activeTeamId, StringComparison.Ordinal));
                var machineNodes = new List<Node>();
                if (_machines.Count == 0)
                {
                    machineNodes.Add(new Div
                    {
                        Class = "mob-card",
                        Children =
                        [
                            new Text("No machines in this team space yet") { Class = "mob-card-muted" },
                        ],
                    });
                }
                else
                {
                    foreach (var machine in _machines)
                    {
                        machineNodes.Add(BuildMachineCard(machine));
                    }
                }

                var machinesSection = new Div
                {
                    Class = "mob-col",
                    Children =
                    [
                        new Text($"{activeTeam?.Name ?? "Team"} · Machines ({_machines.Count})") { Class = "mob-section-title" },
                        .. machineNodes,
                    ],
                };
                machinesSection.Attributes["data-testid"] = "teams-machines-section";
                children.Add(machinesSection);

                // 3. Team shared sessions
                var sessionRows = new List<Node>();
                foreach (var session in _sessions)
                {
                    var captured = session;
                    var matchingMachine = _machines.FirstOrDefault(m =>
                        string.Equals(m.Id, captured.HostId, StringComparison.Ordinal)
                        || string.Equals(m.DeviceId, captured.HostDeviceId, StringComparison.Ordinal));

                    var row = new ListItem
                    {
                        Title = captured.Title,
                        Description = $"{captured.ProjectName ?? "Workspace"} · {captured.AgentId ?? "agent"} · {captured.Status}",
                        Icon = ArcIcons.MessageSquare,
                        Trailing = captured.PendingApprovalCount > 0
                            ? new Span { Class = "mob-pill mob-pill-warning", Children = [new Text($"{captured.PendingApprovalCount} pending")] }
                            : new Span { Class = "mob-pill", Children = [new Text(captured.Status)] },
                        ShowChevron = true,
                        OnClick = ev =>
                        {
                            if (matchingMachine is not null)
                            {
                                _ = OpenMachineAsync(matchingMachine);
                            }
                            else
                            {
                                Navigator?.ShowTab(MainTabsPage.TabActivityId);
                            }
                        },
                    };
                    var wrap = new Div { Style = "width:100%;", Children = [row] };
                    wrap.Attributes["data-testid"] = $"team-session-{captured.Id}";
                    sessionRows.Add(wrap);
                }

                if (sessionRows.Count > 0)
                {
                    var sessionsWrap = new Div
                    {
                        Style = "width:100%;",
                        Children =
                        [
                            new ListGroup
                            {
                                Header = "Shared Sessions",
                                Inset = true,
                                Children = [.. sessionRows],
                            },
                        ],
                    };
                    sessionsWrap.Attributes["data-testid"] = "teams-sessions-section";
                    children.Add(sessionsWrap);
                }
            }
        }

        var body = new Div { Class = "mob-body", Children = [.. children] };
        body.Attributes["data-testid"] = "teams-page";

        return new Page
        {
            Title = "Teams",
            SafeAreaTop = SafeArea?.Top ?? 0,
            SafeAreaBottom = SafeArea?.Bottom ?? 0,
            Scrollable = true,
            Header = new Navbar
            {
                Title = "Teams",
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

    private Node BuildMachineCard(MobileTeamMachine machine)
    {
        var statusPill = machine.IsOnline
            ? new Span { Class = "mob-pill mob-pill-success", Children = [new Text(MobileLangResources.Get(MobileLangResourceKind.MeStatusOnline))] }
            : new Span { Class = "mob-pill", Children = [new Text(MobileLangResources.Get(MobileLangResourceKind.LinkOffline))] };

        var kindLabel = machine.Kind == MobileTeamMachineKind.Cloud ? "Cloud" : "Self-Hosted";
        var meta = string.Join(
            " · ",
            new[] { kindLabel, machine.RegionOrOs, $"access: {machine.AccessLevel}" }.Where(static s => !string.IsNullOrWhiteSpace(s)));

        var tagNodes = new List<Node>();
        foreach (var tag in machine.Tags)
        {
            tagNodes.Add(new Span { Class = "mob-pill", Children = [new Text(tag)] });
        }

        var cardChildren = new List<Node>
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
                            new Text(machine.Name) { Class = "mob-card-title" },
                            new Text(meta) { Class = "mob-card-muted" },
                        ],
                    },
                    statusPill,
                ],
            },
        };

        if (tagNodes.Count > 0)
        {
            cardChildren.Add(new Div { Class = "mob-chip-wrap", Children = [.. tagNodes] });
        }

        var openBtnWrap = new Div
        {
            Children =
            [
                new MobileButton
                {
                    Label = machine.IsOnline ? "Open Machine" : "Inspect Machine",
                    Icon = machine.Kind == MobileTeamMachineKind.Cloud ? ArcIcons.Cloud : ArcIcons.Monitor,
                    Variant = machine.IsOnline ? MobileButtonVariant.Filled : MobileButtonVariant.Tinted,
                    FullWidth = true,
                    Class = "mob-btn-stretch",
                    OnClick = ev => { _ = OpenMachineAsync(machine); },
                },
            ],
        };
        openBtnWrap.Attributes["data-testid"] = $"team-machine-open-{machine.Id}";
        cardChildren.Add(openBtnWrap);

        var card = new Div { Class = "mob-card", Children = [.. cardChildren] };
        card.Attributes["data-testid"] = $"team-machine-{machine.Id}";
        return card;
    }
}
