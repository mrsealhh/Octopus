using AwA.Arc;
using AwA.Arc.Mobile;
using AwAUI.UI;
using Octopus.Mobile.Common;
using Octopus.Mobile.Localization;
using Octopus.Mobile.Shell;
using Octopus.Mobile.Workspace;
using MobileButton = AwA.Arc.Mobile.Button;
using MobileButtonVariant = AwA.Arc.Mobile.ButtonVariant;
using MobileTextArea = AwA.Arc.Mobile.TextArea;

namespace Octopus.Mobile.Bots;

/// <summary>
/// Tab 1 (Bots): searchable list of Bots and Bot Groups, quick calendar entry, and New Bot bottom sheet.
/// </summary>
public sealed class BotsTabView : Component
{
    private string _query = string.Empty;
    private string _filter = "all";
    private bool _newBotOpen;
    private string _newBotName = string.Empty;
    private string _newBotSoul = string.Empty;

    public IRemoteWorkspace? Workspace { get; set; }
    public INavigator? Navigator { get; set; }

    public void OpenNewBotSheet()
    {
        _newBotOpen = true;
        if (IsMounted) Invalidate();
    }

    protected override void OnMount()
    {
        Workspace?.Changed += OnChanged; MobileLangResources.LanguageChanged += OnLanguageChanged;
    }

    protected override void OnUnmount()
    {
        Workspace?.Changed -= OnChanged; MobileLangResources.LanguageChanged -= OnLanguageChanged;
    }

    private void OnChanged() { if (IsMounted) Invalidate(); }
    private void OnLanguageChanged(object? sender, string language) { if (IsMounted) Invalidate(); }

    protected override Node Build()
    {
        var workspace = Workspace ?? MobileHost.Workspace;
        var bots = workspace.Hosts.SelectMany(static h => h.Bots)
            .Where(b => string.IsNullOrWhiteSpace(_query)
                        || b.Name.Contains(_query, StringComparison.OrdinalIgnoreCase)
                        || b.RoleSummary.Contains(_query, StringComparison.OrdinalIgnoreCase))
            .ToList();
        var groups = workspace.Hosts.SelectMany(static h => h.BotGroups)
            .Where(g => string.IsNullOrWhiteSpace(_query)
                        || g.Name.Contains(_query, StringComparison.OrdinalIgnoreCase))
            .ToList();

        var children = new List<Node>
        {
            new Searchbar
            {
                Value = _query,
                ValueChanged = v =>
                {
                    _query = v;
                    if (IsMounted) Invalidate();
                },
                Placeholder = MobileLangResources.Get(MobileLangResourceKind.BotsSearchPlaceholder),
                Clearable = true,
            },
            new Segmented
            {
                Value = _filter,
                ValueChanged = v =>
                {
                    _filter = v;
                    if (IsMounted) Invalidate();
                },
                FullWidth = true,
                Items =
                [
                    new SegmentedItem("all", MobileLangResources.Get(MobileLangResourceKind.BotsFilterAll)),
                    new SegmentedItem("bots", MobileLangResources.Get(MobileLangResourceKind.TabBots)),
                    new SegmentedItem("groups", MobileLangResources.Get(MobileLangResourceKind.GlobalSearchGroupsHeader)),
                ],
            },
        };

        if (_filter is "all" or "bots" && bots.Count > 0)
        {
            var rows = new List<Node>();
            foreach (var bot in bots)
            {
                var captured = bot;
                rows.Add(new ListItem
                {
                    Title = captured.Name,
                    Description = $"{captured.Host.Name} · {captured.RoleSummary}",
                    Leading = MobileAssets.BuildAgentBadge(captured.AgentId, captured.Name, captured.Color, 32),
                    Trailing = new Span { Class = "mob-pill mob-pill-success", Children = [new Text($"{captured.Channels.Count} ch")] },
                    ShowChevron = true,
                    OnClick = _ => Navigator?.ShowBot(captured),
                });
            }
            children.Add(new ListGroup
            {
                Header = MobileLangResources.Get(MobileLangResourceKind.GlobalSearchBotsHeader),
                Inset = true,
                Children = [.. rows],
            });
        }

        if (_filter is "all" or "groups" && groups.Count > 0)
        {
            var rows = new List<Node>();
            foreach (var group in groups)
            {
                var captured = group;
                rows.Add(new ListItem
                {
                    Title = captured.Name,
                    Description = $"{string.Join(", ", captured.MemberNames)} — {captured.LastMessagePreview}",
                    Icon = ArcIcons.Users,
                    ShowChevron = true,
                    OnClick = _ => Navigator?.ShowBotGroup(captured),
                });
            }
            children.Add(new ListGroup
            {
                Header = MobileLangResources.Get(MobileLangResourceKind.GlobalSearchGroupsHeader),
                Inset = true,
                Children = [.. rows],
            });
        }

        children.Add(new MobileButton
        {
            Label = MobileLangResources.Get(MobileLangResourceKind.BotCalendarTitle),
            Icon = ArcIcons.CalendarDays,
            Variant = MobileButtonVariant.Tinted,
            FullWidth = true,
            Class = "mob-btn-stretch",
            OnClick = _ => Navigator?.ShowBotCalendar(),
        });

        if (_newBotOpen)
        {
            children.Add(new Sheet
            {
                Open = true,
                OpenChanged = open =>
                {
                    _newBotOpen = open;
                    if (IsMounted) Invalidate();
                },
                Title = MobileLangResources.Get(MobileLangResourceKind.BotsNewButton),
                ShowGrabber = true,
                Detents = [0.7],
                Children =
                [
                    new Div
                    {
                        Class = "mob-body",
                        Children =
                        [
                            new TextField
                            {
                                Label = "Bot Name",
                                Value = _newBotName,
                                ValueChanged = v =>
                                {
                                    _newBotName = v;
                                    if (IsMounted) Invalidate();
                                },
                            },
                            new MobileTextArea
                            {
                                Label = "Soul / Instructions",
                                Value = _newBotSoul,
                                ValueChanged = v =>
                                {
                                    _newBotSoul = v;
                                    if (IsMounted) Invalidate();
                                },
                                Rows = 3,
                            },
                            new MobileButton
                            {
                                Label = MobileLangResources.Get(MobileLangResourceKind.Save),
                                Variant = MobileButtonVariant.Filled,
                                FullWidth = true,
                                Class = "mob-btn-stretch",
                                OnClick = _ => CreateBot(workspace),
                            },
                        ],
                    },
                ],
            });
        }

        var root = new Div { Class = "mob-body", Children = [.. children] };
        root.Attributes["data-testid"] = "bots-tab-view";
        return root;
    }

    private void CreateBot(IRemoteWorkspace workspace)
    {
        var host = workspace.Hosts.FirstOrDefault(static h => h.IsPaired && h.IsOnline);
        if (host is null || string.IsNullOrWhiteSpace(_newBotName)) return;
        _ = workspace.CreateBotAsync(host, _newBotName.Trim(), "claude", _newBotSoul);
        _newBotName = string.Empty;
        _newBotSoul = string.Empty;
        _newBotOpen = false;
        if (IsMounted) Invalidate();
    }
}
