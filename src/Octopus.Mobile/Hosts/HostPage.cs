using AwA.Arc;
using AwA.Arc.Mobile;
using AwAUI.UI;
using Octopus.Mobile.Common;
using Octopus.Mobile.Localization;
using Octopus.Mobile.Platform;
using Octopus.Mobile.Shell;
using Octopus.Mobile.Workspace;
using MobileButton = AwA.Arc.Mobile.Button;
using MobileButtonVariant = AwA.Arc.Mobile.ButtonVariant;
using MobileTextArea = AwA.Arc.Mobile.TextArea;

namespace Octopus.Mobile.Hosts;

/// <summary>
/// Single host overview with platform management shortcuts (Usage, Tunnels, Desktop Settings),
/// search &amp; status filter chips (<c>All</c> / <c>Attention</c> / <c>Working</c>), projects, active sessions,
/// and a bottom <see cref="Sheet"/> with Project &amp; Agent pickers to start new sessions.
/// </summary>
public sealed class HostPage : Component
{
    private string _searchQuery = string.Empty;
    private string _statusFilter = "all";
    private bool _newSessionOpen;
    private string _sessionKind = "agent";
    private string? _selectedProjectId;
    private string? _selectedAgentId;
    private string _prompt = string.Empty;
    private bool _creatingSession;
    private string? _createError;
    private CancellationTokenSource? _createCts;

    public required RemoteHost Host { get; set; }
    public IRemoteWorkspace? Workspace { get; set; }
    public INavigator? Navigator { get; set; }
    public MobileSafeAreaState? SafeArea { get; set; }

    public string SearchQuery => _searchQuery;
    public string StatusFilter => _statusFilter;
    public string? SelectedProjectId => _selectedProjectId ?? Host.Projects.FirstOrDefault()?.Id;
    public string? SelectedAgentId => _selectedAgentId ?? Host.Agents.FirstOrDefault()?.Id ?? "claude";

    public void SetSearchQuery(string query)
    {
        _searchQuery = query ?? string.Empty;
        if (IsMounted) Invalidate();
    }

    public void SetStatusFilter(string filter)
    {
        _statusFilter = filter is "attention" or "working" ? filter : "all";
        if (IsMounted) Invalidate();
    }

    public void SelectProject(string projectId)
    {
        _selectedProjectId = projectId;
        if (IsMounted) Invalidate();
    }

    public void SelectAgent(string agentId)
    {
        _selectedAgentId = agentId;
        if (IsMounted) Invalidate();
    }

    public IReadOnlyList<RemoteSession> GetFilteredSessions()
    {
        var q = _searchQuery.Trim();
        var sessions = Host.Projects
            .SelectMany(static p => p.Sessions)
            .Where(s => MatchesStatusFilter(s, _statusFilter))
            .Where(s => q.Length == 0
                || s.Title.Contains(q, StringComparison.OrdinalIgnoreCase)
                || s.Project.Name.Contains(q, StringComparison.OrdinalIgnoreCase)
                || (s.Summary?.Contains(q, StringComparison.OrdinalIgnoreCase) ?? false)
                || (s.AgentId?.Contains(q, StringComparison.OrdinalIgnoreCase) ?? false));

        return MobilePreferences.Current.SessionSortOrder == MobileSessionSortOrder.OldestFirst
            ? [.. sessions.OrderBy(static s => s.LastActivityAt)]
            : [.. sessions.OrderByDescending(static s => s.LastActivityAt)];
    }

    protected override void OnMount()
    {
        _selectedProjectId ??= Host.Projects.FirstOrDefault()?.Id;
        _selectedAgentId ??= Host.Agents.FirstOrDefault()?.Id ?? "claude";
        Workspace?.Changed += OnChanged;
        SafeArea?.SafeAreaChanged += OnSafeAreaChanged;
    }

    protected override void OnUnmount()
    {
        Workspace?.Changed -= OnChanged;
        SafeArea?.SafeAreaChanged -= OnSafeAreaChanged;
        CancelCreate();
    }

    private void OnChanged() => MobileUiDispatcher.Post(() => { if (IsMounted) Invalidate(); });
    private void OnSafeAreaChanged(AwAUI.Platform.Thickness _) { if (IsMounted) Invalidate(); }

    private void CancelCreate()
    {
        var cts = Interlocked.Exchange(ref _createCts, null);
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

    protected override Node Build()
    {
        var workspace = Workspace ?? MobileHost.Workspace;
        var children = new List<Node>();

        // Platform management shortcuts (Usage, Tunnels, Desktop Settings)
        var platformShortcuts = new Div
        {
            Class = "mob-chip-wrap",
            Children =
            [
                BuildPlatformShortcutButton("host-open-usage", MobileLangResources.Get(MobileLangResourceKind.UsageTitle), ArcIcons.Sparkles, () => Navigator?.ShowUsage(Host)),
                BuildPlatformShortcutButton("host-open-tunnels", MobileLangResources.Get(MobileLangResourceKind.TunnelsTitle), ArcIcons.Link2, () => Navigator?.ShowTunnels(Host)),
                BuildPlatformShortcutButton("host-open-desktop-settings", MobileLangResources.Get(MobileLangResourceKind.DesktopSettingsTitle), ArcIcons.Settings, () => Navigator?.ShowDesktopSettings(Host)),
            ],
        };
        platformShortcuts.Attributes["data-testid"] = "host-platform-actions";
        children.Add(platformShortcuts);

        // Search input + status filter chips
        children.Add(new Searchbar
        {
            Value = _searchQuery,
            ValueChanged = v => SetSearchQuery(v),
            Placeholder = MobileLangResources.Get(MobileLangResourceKind.GlobalSearchPlaceholder),
            Clearable = true,
        });

        children.Add(new Segmented
        {
            Value = _statusFilter,
            FullWidth = true,
            ValueChanged = v => SetStatusFilter(v),
            Items =
            [
                new SegmentedItem("all", MobileLangResources.Get(MobileLangResourceKind.HostFilterAll)),
                new SegmentedItem("attention", MobileLangResources.Get(MobileLangResourceKind.HostFilterAttention)),
                new SegmentedItem("working", MobileLangResources.Get(MobileLangResourceKind.HostFilterWorking)),
            ],
        });

        var q = _searchQuery.Trim();
        var filteredProjects = Host.Projects
            .Where(p => q.Length == 0
                || p.Name.Contains(q, StringComparison.OrdinalIgnoreCase)
                || p.Path.Contains(q, StringComparison.OrdinalIgnoreCase)
                || p.Sessions.Any(s => s.Title.Contains(q, StringComparison.OrdinalIgnoreCase)))
            .ToList();
        var filteredSessions = GetFilteredSessions();

        if (Host.Projects.Count == 0)
        {
            children.Add(new Div
            {
                Class = "mob-card",
                Children =
                [
                    new Text(MobileLangResources.Get(MobileLangResourceKind.HostEmpty)) { Class = "mob-card-muted" },
                ],
            });
        }
        else
        {
            if (filteredProjects.Count > 0)
            {
                var projRows = new List<Node>();
                foreach (var project in filteredProjects)
                {
                    var captured = project;
                    projRows.Add(new ListItem
                    {
                        Title = captured.Name,
                        Description = $"{captured.Path} · {captured.Sessions.Count} sessions",
                        Leading = MobileAssets.BuildAgentBadge(null, captured.Name, captured.Color, 30),
                        ShowChevron = true,
                        OnClick = _ => Navigator?.ShowProjectHub(captured),
                    });
                }
                children.Add(new ListGroup
                {
                    Header = MobileLangResources.Get(MobileLangResourceKind.GlobalSearchProjectsHeader),
                    Inset = true,
                    Children = [.. projRows],
                });
            }

            if (filteredSessions.Count > 0)
            {
                var sessionRows = new List<Node>();
                foreach (var session in filteredSessions)
                {
                    var captured = session;
                    var item = new ListItem
                    {
                        Title = captured.Title,
                        Description = $"{captured.Project.Name} · {captured.Summary ?? captured.Subtitle}",
                        Leading = MobileAssets.BuildAgentBadge(captured.AgentId, captured.Title, captured.Project.Color, 28),
                        Trailing = ActivityTabView.BuildActivityPill(captured.Activity),
                        ShowChevron = true,
                        OnClick = _ => Navigator?.ShowSession(captured),
                    };
                    var itemWrap = new Div { Style = "width:100%;", Children = [item] };
                    itemWrap.Attributes["data-testid"] = $"host-session-{captured.Id}";
                    sessionRows.Add(itemWrap);
                }

                children.Add(new ListGroup
                {
                    Header = MobileLangResources.Get(MobileLangResourceKind.GlobalSearchSessionsHeader),
                    Inset = true,
                    Children = [.. sessionRows],
                });
            }
            else
            {
                children.Add(new Div
                {
                    Class = "mob-card",
                    Children = [new Text(MobileLangResources.Get(MobileLangResourceKind.HostFilterEmpty)) { Class = "mob-card-muted" }],
                });
            }
        }

        // New Session Sheet with Project & Agent pickers
        var sheetChildren = new List<Node>
        {
            new Segmented
            {
                Value = _sessionKind,
                ValueChanged = v =>
                {
                    _sessionKind = v;
                    if (IsMounted) Invalidate();
                },
                FullWidth = true,
                Items =
                [
                    new SegmentedItem("agent", "Agent", ArcIcons.Sparkles),
                    new SegmentedItem("terminal", MobileLangResources.Get(MobileLangResourceKind.Terminal), ArcIcons.Terminal),
                ],
            },
        };

        if (Host.Projects.Count > 0)
        {
            var currentProjectId = SelectedProjectId;
            var projectChips = new List<Node>();
            foreach (var project in Host.Projects)
            {
                var captured = project;
                var selected = string.Equals(captured.Id, currentProjectId, StringComparison.Ordinal);
                var btn = new MobileButton
                {
                    Label = captured.Name,
                    Variant = selected ? MobileButtonVariant.Filled : MobileButtonVariant.Tinted,
                    OnClick = ev => SelectProject(captured.Id),
                };
                var btnWrap = new Div { Children = [btn] };
                btnWrap.Attributes["data-testid"] = $"new-session-project-{captured.Id}";
                projectChips.Add(btnWrap);
            }
            sheetChildren.Add(new Text(MobileLangResources.Get(MobileLangResourceKind.NewSessionProject)) { Class = "mob-section-title" });
            sheetChildren.Add(new Div { Class = "mob-chip-wrap", Children = [.. projectChips] });
        }

        if (_sessionKind == "agent")
        {
            var agents = Host.Agents.Count > 0
                ? Host.Agents
                : [new AgentOption("claude", "Claude", "C", "#D97757", [], []), new AgentOption("codex", "Codex", "X", "#10A37F", [], [])];
            var currentAgentId = SelectedAgentId;
            var agentChips = new List<Node>();
            foreach (var agent in agents)
            {
                var captured = agent;
                var selected = string.Equals(captured.Id, currentAgentId, StringComparison.OrdinalIgnoreCase);
                var btn = new MobileButton
                {
                    Label = captured.Name,
                    Variant = selected ? MobileButtonVariant.Filled : MobileButtonVariant.Tinted,
                    OnClick = ev => SelectAgent(captured.Id),
                };
                var btnWrap = new Div { Children = [btn] };
                btnWrap.Attributes["data-testid"] = $"new-session-agent-{captured.Id}";
                agentChips.Add(btnWrap);
            }
            sheetChildren.Add(new Text(MobileLangResources.Get(MobileLangResourceKind.DetailAgent)) { Class = "mob-section-title" });
            sheetChildren.Add(new Div { Class = "mob-chip-wrap", Children = [.. agentChips] });
        }

        sheetChildren.Add(new MobileTextArea
        {
            Label = MobileLangResources.Get(MobileLangResourceKind.NewSessionPrompt),
            Placeholder = MobileLangResources.Get(MobileLangResourceKind.NewSessionPromptPlaceholder),
            Value = _prompt,
            ValueChanged = v =>
            {
                _prompt = v;
                _createError = null;
                if (IsMounted) Invalidate();
            },
            Rows = 3,
        });

        if (!string.IsNullOrWhiteSpace(_createError))
        {
            sheetChildren.Add(new Text(_createError) { Class = "mob-pill mob-pill-danger" });
        }

        sheetChildren.Add(new MobileButton
        {
            Label = MobileLangResources.Get(MobileLangResourceKind.NewSessionStart),
            Variant = MobileButtonVariant.Filled,
            FullWidth = true,
            Disabled = _creatingSession,
            IsLoading = _creatingSession,
            Class = "mob-btn-stretch",
            OnClick = ev => { _ = StartNewSessionAsync(workspace); },
        });

        var sheet = new Sheet
        {
            Open = _newSessionOpen,
            OpenChanged = open =>
            {
                _newSessionOpen = open;
                if (IsMounted) Invalidate();
            },
            Title = MobileLangResources.Get(MobileLangResourceKind.NewSession),
            ShowGrabber = true,
            Detents = [0.8],
            Children =
            [
                new Div
                {
                    Class = "mob-body",
                    Children = [.. sheetChildren],
                },
            ],
        };

        return new Page
        {
            Title = Host.Name,
            SafeAreaTop = SafeArea?.Top ?? 0,
            SafeAreaBottom = SafeArea?.Bottom ?? 0,
            Scrollable = true,
            Header = new Navbar
            {
                Title = Host.Name,
                Subtitle = Host.Link == HostLink.Lan
                    ? MobileLangResources.Get(MobileLangResourceKind.LinkLan)
                    : Host.Link == HostLink.Relay
                        ? MobileLangResources.Get(MobileLangResourceKind.LinkRelay)
                        : MobileLangResources.Get(MobileLangResourceKind.LinkOffline),
                ShowBackButton = true,
                BackLabel = MobileLangResources.Get(MobileLangResourceKind.Back),
                OnBack = () => Navigator?.Back(),
                Trailing = new IconButton
                {
                    Icon = ArcIcons.Plus,
                    Variant = IconButtonVariant.Tinted,
                    AriaLabel = MobileLangResources.Get(MobileLangResourceKind.NewSession),
                    OnClick = ev =>
                    {
                        _newSessionOpen = true;
                        _createError = null;
                        if (IsMounted) Invalidate();
                    },
                },
            },
            Overlay = sheet,
            Children = [new Div { Class = "mob-body", Children = [.. children] }],
        };
    }

    private static Node BuildPlatformShortcutButton(string testId, string label, AwAUI.Svg.SvgDocument icon, Action onClick)
    {
        var btn = new MobileButton
        {
            Label = label,
            Icon = icon,
            Variant = MobileButtonVariant.Tinted,
            OnClick = _ => onClick(),
        };
        var btnWrap = new Div { Children = [btn] };
        btnWrap.Attributes["data-testid"] = testId;
        return btnWrap;
    }

    private static bool MatchesStatusFilter(RemoteSession session, string filter) => filter switch
    {
        "attention" => session.Activity is SessionActivity.Waiting or SessionActivity.Error,
        "working" => session.Activity == SessionActivity.Working,
        _ => true,
    };

    public async Task StartNewSessionAsync(IRemoteWorkspace workspace)
    {
        if (_creatingSession || Host.Projects.Count == 0) return;

        CancelCreate();
        var cts = new CancellationTokenSource();
        _createCts = cts;
        var ct = cts.Token;

        _creatingSession = true;
        _createError = null;
        if (IsMounted) Invalidate();

        try
        {
            var project = Host.Projects.FirstOrDefault(p => string.Equals(p.Id, SelectedProjectId, StringComparison.Ordinal))
                ?? Host.Projects[0];
            var kind = _sessionKind == "terminal" ? SessionKind.Terminal : SessionKind.Agent;
            var agentId = kind == SessionKind.Agent ? SelectedAgentId : null;
            var prompt = _prompt;
            var created = await workspace.CreateSessionAsync(project, new NewSessionRequest(kind, agentId, Prompt: prompt), ct)
                .ConfigureAwait(false);
            if (ct.IsCancellationRequested) return;

            MobileUiDispatcher.Post(() =>
            {
                if (!IsMounted || ct.IsCancellationRequested) return;
                _prompt = string.Empty;
                _newSessionOpen = false;
                _creatingSession = false;
                Invalidate();
                Navigator?.ShowSession(created);
            });
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or TimeoutException)
        {
            MobileUiDispatcher.Post(() =>
            {
                if (!IsMounted || ct.IsCancellationRequested) return;
                _creatingSession = false;
                _createError = ex.Message;
                Invalidate();
            });
        }
    }
}
