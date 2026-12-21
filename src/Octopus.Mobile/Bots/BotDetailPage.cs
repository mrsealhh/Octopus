using System.Text;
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
using MobileSwitch = AwA.Arc.Mobile.Switch;
using MobileTextArea = AwA.Arc.Mobile.TextArea;

namespace Octopus.Mobile.Bots;

/// <summary>
/// Interactive Bot Space page with <see cref="Segmented"/> navigation across Space (editable SOUL.md / MEMORY.md + Work Items),
/// Chats (Create Chat / Open Chat), Channels (enable/disable toggles), and Settings (Pause/Resume + Calendar).
/// </summary>
public sealed class BotDetailPage : Component
{
    private string _activeTab = "home";
    private string _selectedDoc = "SOUL.md";
    private string _docDraft = string.Empty;
    private byte[] _docExpectedBytes = [];
    private bool _savingDoc;
    private string? _docStatus;
    private string? _errorText;
    private string _newChatTitle = string.Empty;
    private bool _creatingChat;

    public required RemoteBot Bot { get; set; }
    public BotDetailTab InitialTab { get; set; } = BotDetailTab.Home;
    public IRemoteWorkspace? Workspace { get; set; }
    public INavigator? Navigator { get; set; }
    public MobileSafeAreaState? SafeArea { get; set; }

    public string ActiveTab => _activeTab;
    public string SelectedDocument => _selectedDoc;
    public string DocumentDraft
    {
        get => _docDraft;
        set
        {
            _docDraft = value ?? string.Empty;
            if (IsMounted) Invalidate();
        }
    }

    public string? DocumentStatus => _docStatus;
    public string? ErrorText => _errorText;

    protected override void OnMount()
    {
        _activeTab = InitialTab switch
        {
            BotDetailTab.Channels => "channels",
            BotDetailTab.Settings => "settings",
            BotDetailTab.Sessions => "sessions",
            _ => "home",
        };
        _docDraft = Bot.SoulMarkdown;
        _docExpectedBytes = Encoding.UTF8.GetBytes(_docDraft);
        Workspace?.Changed += OnChanged;
        SafeArea?.SafeAreaChanged += OnSafeAreaChanged;
        _ = LoadDocumentAsync(_selectedDoc);
    }

    protected override void OnUnmount()
    {
        Workspace?.Changed -= OnChanged;
        SafeArea?.SafeAreaChanged -= OnSafeAreaChanged;
    }

    private void OnChanged() => MobileUiDispatcher.Post(() => { if (IsMounted) Invalidate(); });
    private void OnSafeAreaChanged(AwAUI.Platform.Thickness _) { if (IsMounted) Invalidate(); }

    public void SelectTab(string tab)
    {
        _activeTab = tab is "sessions" or "channels" or "settings" ? tab : "home";
        if (IsMounted) Invalidate();
    }

    public async Task LoadDocumentAsync(string fileName, CancellationToken cancellationToken = default)
    {
        var workspace = Workspace ?? MobileHost.Workspace;
        _selectedDoc = string.Equals(fileName, "MEMORY.md", StringComparison.OrdinalIgnoreCase) ? "MEMORY.md" : "SOUL.md";
        _docStatus = null;
        _errorText = null;
        try
        {
            var doc = await workspace.ReadBotDocumentAsync(Bot, _selectedDoc, cancellationToken).ConfigureAwait(false);
            MobileUiDispatcher.Post(() =>
            {
                _docDraft = doc.Text;
                _docExpectedBytes = doc.RawBytes;
                if (IsMounted) Invalidate();
            });
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or TimeoutException)
        {
            MobileUiDispatcher.Post(() =>
            {
                _errorText = ex.Message;
                if (IsMounted) Invalidate();
            });
        }
    }

    public async Task SaveDocumentAsync(CancellationToken cancellationToken = default)
    {
        if (_savingDoc) return;
        var workspace = Workspace ?? MobileHost.Workspace;
        _savingDoc = true;
        _errorText = null;
        _docStatus = null;
        if (IsMounted) Invalidate();

        try
        {
            var content = _docDraft;
            await workspace.WriteBotDocumentAsync(Bot, _selectedDoc, _docExpectedBytes, content, cancellationToken).ConfigureAwait(false);
            MobileUiDispatcher.Post(() =>
            {
                _docExpectedBytes = Encoding.UTF8.GetBytes(content);
                _savingDoc = false;
                _docStatus = MobileLangResources.Get(MobileLangResourceKind.BotControlDocEditorSaved);
                if (IsMounted) Invalidate();
            });
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or TimeoutException)
        {
            MobileUiDispatcher.Post(() =>
            {
                _savingDoc = false;
                _errorText = ex.Message;
                if (IsMounted) Invalidate();
            });
        }
    }

    public async Task<RemoteSession?> CreateChatAsync(string? title = null, CancellationToken cancellationToken = default)
    {
        if (_creatingChat) return null;
        var workspace = Workspace ?? MobileHost.Workspace;
        _creatingChat = true;
        _errorText = null;
        if (IsMounted) Invalidate();

        try
        {
            var chatTitle = string.IsNullOrWhiteSpace(title) ? _newChatTitle : title;
            var created = await workspace.CreateBotChatAsync(Bot, chatTitle, Bot.AgentId, cancellationToken).ConfigureAwait(false);
            MobileUiDispatcher.Post(() =>
            {
                _newChatTitle = string.Empty;
                _creatingChat = false;
                if (IsMounted) Invalidate();
                Navigator?.ShowSession(created);
            });
            return created;
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or TimeoutException or NotSupportedException)
        {
            MobileUiDispatcher.Post(() =>
            {
                _creatingChat = false;
                _errorText = ex.Message;
                if (IsMounted) Invalidate();
            });
            return null;
        }
    }

    public async Task OpenChatAsync(RemoteSession chat, CancellationToken cancellationToken = default)
    {
        var workspace = Workspace ?? MobileHost.Workspace;
        try
        {
            var opened = await workspace.OpenBotChatAsync(Bot, chat, cancellationToken).ConfigureAwait(false);
            MobileUiDispatcher.Post(() => Navigator?.ShowSession(opened));
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or TimeoutException)
        {
            MobileUiDispatcher.Post(() =>
            {
                _errorText = ex.Message;
                if (IsMounted) Invalidate();
            });
        }
    }

    public async Task TogglePausedAsync(bool isPaused, CancellationToken cancellationToken = default)
    {
        var workspace = Workspace ?? MobileHost.Workspace;
        try
        {
            await workspace.SetBotPausedAsync(Bot, isPaused, cancellationToken).ConfigureAwait(false);
            MobileUiDispatcher.Post(() =>
            {
                _errorText = null;
                if (IsMounted) Invalidate();
            });
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or TimeoutException)
        {
            MobileUiDispatcher.Post(() =>
            {
                _errorText = ex.Message;
                if (IsMounted) Invalidate();
            });
        }
    }

    public async Task ToggleChannelAsync(BotChannelBinding channel, bool enabled, CancellationToken cancellationToken = default)
    {
        var workspace = Workspace ?? MobileHost.Workspace;
        try
        {
            await workspace.ToggleBotChannelAsync(Bot, channel, enabled, cancellationToken).ConfigureAwait(false);
            MobileUiDispatcher.Post(() =>
            {
                _errorText = null;
                if (IsMounted) Invalidate();
            });
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or TimeoutException)
        {
            MobileUiDispatcher.Post(() =>
            {
                _errorText = ex.Message;
                if (IsMounted) Invalidate();
            });
        }
    }

    public async Task ToggleWorkItemAsync(RemoteBotWorkItem item, CancellationToken cancellationToken = default)
    {
        var workspace = Workspace ?? MobileHost.Workspace;
        var nextStatus = item.IsClosed ? "planned" : "done";
        try
        {
            await workspace.ResolveBotWorkItemAsync(Bot, item, nextStatus, cancellationToken).ConfigureAwait(false);
            MobileUiDispatcher.Post(() =>
            {
                _errorText = null;
                if (IsMounted) Invalidate();
            });
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or TimeoutException)
        {
            MobileUiDispatcher.Post(() =>
            {
                _errorText = ex.Message;
                if (IsMounted) Invalidate();
            });
        }
    }

    protected override Node Build()
    {
        var body = _activeTab switch
        {
            "channels" => BuildChannelsView(),
            "settings" => BuildSettingsView(),
            "sessions" => BuildSessionsView(),
            _ => BuildHomeView(),
        };

        var bodyChildren = new List<Node>
        {
            new Segmented
            {
                Value = _activeTab,
                ValueChanged = v => SelectTab(v),
                FullWidth = true,
                Items =
                [
                    new SegmentedItem("home", MobileLangResources.Get(MobileLangResourceKind.BotsTabHome)),
                    new SegmentedItem("sessions", MobileLangResources.Get(MobileLangResourceKind.BotsTabSessions)),
                    new SegmentedItem("channels", MobileLangResources.Get(MobileLangResourceKind.BotsTabConnectors)),
                    new SegmentedItem("settings", MobileLangResources.Get(MobileLangResourceKind.BotsTabSettings)),
                ],
            },
        };

        if (!string.IsNullOrWhiteSpace(_errorText))
        {
            bodyChildren.Add(new Div { Class = "mob-card", Children = [new Text(_errorText) { Class = "mob-pill mob-pill-danger" }] });
        }

        bodyChildren.Add(body);

        return new Page
        {
            Title = Bot.Name,
            SafeAreaTop = SafeArea?.Top ?? 0,
            SafeAreaBottom = SafeArea?.Bottom ?? 0,
            Scrollable = true,
            Header = new Navbar
            {
                Title = Bot.Name,
                Subtitle = $"{Bot.Host.Name} · {Bot.AgentId}" + (Bot.IsPaused ? $" · {MobileLangResources.Get(MobileLangResourceKind.BotsStatusPaused)}" : string.Empty),
                ShowBackButton = true,
                BackLabel = MobileLangResources.Get(MobileLangResourceKind.Back),
                OnBack = () => Navigator?.Back(),
                Trailing = new IconButton
                {
                    Icon = ArcIcons.CalendarDays,
                    Variant = IconButtonVariant.Plain,
                    AriaLabel = MobileLangResources.Get(MobileLangResourceKind.BotCalendarTitle),
                    OnClick = _ => Navigator?.ShowBotCalendar(Bot),
                },
            },
            Children = [new Div { Class = "mob-body", Children = [.. bodyChildren] }],
        };
    }

    private Node BuildHomeView()
    {
        var sections = new List<Node>();

        // Profile header + Quick Pause/Resume status pill
        var statusPill = Bot.IsPaused
            ? new Span { Class = "mob-pill mob-pill-warning", Children = [new Text(MobileLangResources.Get(MobileLangResourceKind.BotsStatusPaused))] }
            : new Span { Class = "mob-pill mob-pill-success", Children = [new Text(MobileLangResources.Get(MobileLangResourceKind.BotControlConnected))] };

        sections.Add(new Div
        {
            Class = "mob-card",
            Children =
            [
                new Div
                {
                    Class = "mob-row",
                    Children =
                    [
                        MobileAssets.BuildAgentBadge(Bot.AgentId, Bot.Name, Bot.Color, 36),
                        new Div
                        {
                            Class = "mob-col",
                            Children =
                            [
                                new Text(Bot.Name) { Class = "mob-card-title" },
                                new Text(Bot.RoleSummary) { Class = "mob-card-muted" },
                            ],
                        },
                        statusPill,
                    ],
                },
            ],
        });

        // Editable SOUL.md & MEMORY.md card
        var docChildren = new List<Node>
        {
            new Segmented
            {
                Value = _selectedDoc,
                FullWidth = true,
                ValueChanged = v => { _ = LoadDocumentAsync(v); },
                Items =
                [
                    new SegmentedItem("SOUL.md", "SOUL.md"),
                    new SegmentedItem("MEMORY.md", "MEMORY.md"),
                ],
            },
            new MobileTextArea
            {
                Label = _selectedDoc,
                Placeholder = MobileLangResources.Get(MobileLangResourceKind.BotControlDocEditorPlaceholder),
                Value = _docDraft,
                ValueChanged = v =>
                {
                    _docDraft = v;
                    _docStatus = null;
                    if (IsMounted) Invalidate();
                },
                Rows = 5,
            },
        };

        if (!string.IsNullOrWhiteSpace(_docStatus))
        {
            docChildren.Add(new Text(_docStatus) { Class = "mob-pill mob-pill-success" });
        }

        var saveBtn = new MobileButton
        {
            Label = MobileLangResources.Get(MobileLangResourceKind.BotControlDocEditorSave),
            Variant = MobileButtonVariant.Filled,
            FullWidth = true,
            Disabled = _savingDoc,
            IsLoading = _savingDoc,
            Class = "mob-btn-stretch",
            OnClick = ev => { _ = SaveDocumentAsync(); },
        };
        var saveWrap = new Div { Style = "width:100%;", Children = [saveBtn] };
        saveWrap.Attributes["data-testid"] = "bot-doc-save-btn";
        docChildren.Add(saveWrap);

        var docCard = new Div { Class = "mob-card", Children = [.. docChildren] };
        docCard.Attributes["data-testid"] = "bot-doc-editor-card";
        sections.Add(docCard);

        // Work Items list with status toggle / resolve
        sections.Add(new Text(MobileLangResources.Get(MobileLangResourceKind.BotsHomeWorkItemsHeader)) { Class = "mob-section-title" });
        if (Bot.Items.Count == 0)
        {
            sections.Add(new Div
            {
                Class = "mob-card",
                Children = [new Text(MobileLangResources.Get(MobileLangResourceKind.BotsHomeWorkItemsEmpty)) { Class = "mob-card-muted" }],
            });
        }
        else
        {
            var rows = new List<Node>();
            foreach (var item in Bot.Items)
            {
                var captured = item;
                var btn = new MobileButton
                {
                    Label = captured.IsClosed
                        ? MobileLangResources.Get(MobileLangResourceKind.BotsSessionsReopen)
                        : MobileLangResources.Get(MobileLangResourceKind.BotCalendarMarkDone),
                    Variant = captured.IsClosed ? MobileButtonVariant.Tinted : MobileButtonVariant.Filled,
                    OnClick = ev => { _ = ToggleWorkItemAsync(captured); },
                };
                var btnWrap = new Div { Children = [btn] };
                btnWrap.Attributes["data-testid"] = $"bot-workitem-toggle-{captured.Id}";
                rows.Add(new ListCell
                {
                    Title = $"#{captured.Number} {captured.Title}",
                    Subtitle = $"{captured.Status}{(string.IsNullOrWhiteSpace(captured.Meta) ? string.Empty : " · " + captured.Meta)}",
                    Trailing = btnWrap,
                });
            }
            sections.Add(new ListGroup { Inset = true, Children = [.. rows] });
        }

        return new Div { Class = "mob-col", Style = "gap: 12px;", Children = [.. sections] };
    }

    private Node BuildSessionsView()
    {
        var items = new List<Node>
        {
            new Div
            {
                Class = "mob-card",
                Children =
                [
                    new TextField
                    {
                        Label = MobileLangResources.Get(MobileLangResourceKind.BotsNewChatTitleLabel),
                        Placeholder = MobileLangResources.Get(MobileLangResourceKind.BotsNewChatTitlePlaceholder),
                        Value = _newChatTitle,
                        ValueChanged = v => { _newChatTitle = v; if (IsMounted) Invalidate(); },
                    },
                    new MobileButton
                    {
                        Label = MobileLangResources.Get(MobileLangResourceKind.BotsNewChatStart),
                        Icon = ArcIcons.Plus,
                        Variant = MobileButtonVariant.Filled,
                        FullWidth = true,
                        Disabled = _creatingChat,
                        IsLoading = _creatingChat,
                        Class = "mob-btn-stretch",
                        OnClick = ev => { _ = CreateChatAsync(); },
                    },
                ],
            },
        };

        if (Bot.Sessions.Count == 0)
        {
            items.Add(new Div
            {
                Class = "mob-card",
                Children = [new Text(MobileLangResources.Get(MobileLangResourceKind.BotsSessionsEmpty)) { Class = "mob-card-muted" }],
            });
        }
        else
        {
            var rows = new List<Node>();
            foreach (var session in Bot.Sessions)
            {
                var captured = session;
                rows.Add(new ListItem
                {
                    Title = captured.Title,
                    Description = captured.Summary ?? captured.Subtitle,
                    ShowChevron = true,
                    OnClick = ev => { _ = OpenChatAsync(captured); },
                });
            }
            items.Add(new ListGroup { Inset = true, Children = [.. rows] });
        }

        var container = new Div { Class = "mob-col", Style = "gap: 12px;", Children = [.. items] };
        container.Attributes["data-testid"] = "bot-sessions-view";
        return container;
    }

    private Node BuildChannelsView()
    {
        if (Bot.Channels.Count == 0)
        {
            return new Div
            {
                Class = "mob-card",
                Children = [new Text(MobileLangResources.Get(MobileLangResourceKind.BotsConnectorsEmpty)) { Class = "mob-card-muted" }],
            };
        }

        var rows = new List<Node>();
        foreach (var channel in Bot.Channels)
        {
            var captured = channel;
            rows.Add(new ListCell
            {
                Title = captured.ChannelName,
                Subtitle = $"{captured.AppId} · {captured.Status}",
                Icon = ArcIcons.Link2,
                Trailing = new MobileSwitch
                {
                    Checked = captured.Connected,
                    CheckedChanged = enabled => { _ = ToggleChannelAsync(captured, enabled); },
                },
            });
        }

        var group = new ListGroup
        {
            Header = MobileLangResources.Get(MobileLangResourceKind.BotsConnectorsHeader),
            Inset = true,
            Children = [.. rows],
        };
        var groupWrap = new Div { Style = "width:100%;", Children = [group] };
        groupWrap.Attributes["data-testid"] = "bot-channels-group";
        return groupWrap;
    }

    private Node BuildSettingsView()
    {
        var group = new ListGroup
        {
            Header = MobileLangResources.Get(MobileLangResourceKind.BotsSettingsSectionAutonomy),
            Inset = true,
            Children =
            [
                new ListCell
                {
                    Title = MobileLangResources.Get(MobileLangResourceKind.BotsSettingsEnabled),
                    Subtitle = MobileLangResources.Get(MobileLangResourceKind.BotsSettingsEnabledHint),
                    Trailing = new MobileSwitch
                    {
                        Checked = !Bot.IsPaused,
                        CheckedChanged = enabled => { _ = TogglePausedAsync(!enabled); },
                    },
                },
                new ListCell
                {
                    Title = MobileLangResources.Get(MobileLangResourceKind.BotsSettingsAgent),
                    Value = Bot.AgentId,
                },
                new ListCell
                {
                    Title = MobileLangResources.Get(MobileLangResourceKind.BotsSettingsHost),
                    Value = Bot.Host.Name,
                },
            ],
        };

        var container = new Div
        {
            Class = "mob-col",
            Style = "gap: 12px;",
            Children =
            [
                group,
                new MobileButton
                {
                    Label = MobileLangResources.Get(MobileLangResourceKind.BotCalendarTitle),
                    Icon = ArcIcons.Clock,
                    Variant = MobileButtonVariant.Tinted,
                    FullWidth = true,
                    Class = "mob-btn-stretch",
                    OnClick = _ => Navigator?.ShowBotCalendar(Bot),
                },
            ],
        };
        container.Attributes["data-testid"] = "bot-settings-view";
        return container;
    }
}
