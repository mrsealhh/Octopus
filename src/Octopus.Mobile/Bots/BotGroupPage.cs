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

namespace Octopus.Mobile.Bots;

/// <summary>
/// Multi-bot collaborative group room displaying group members, transcript messages,
/// and a room composer (instead of redirecting to an arbitrary single bot).
/// </summary>
public sealed class BotGroupPage : Component
{
    private readonly List<(string Sender, string Body, bool IsUser, DateTimeOffset Timestamp)> _messages = [];
    private string _draft = string.Empty;
    private bool _sending;
    private string? _error;

    public required RemoteBotGroup Group { get; set; }
    public IRemoteWorkspace? Workspace { get; set; }
    public INavigator? Navigator { get; set; }
    public MobileSafeAreaState? SafeArea { get; set; }

    public string Draft
    {
        get => _draft;
        set
        {
            _draft = value ?? string.Empty;
            if (IsMounted) Invalidate();
        }
    }

    protected override void OnMount()
    {
        if (_messages.Count == 0 && !string.IsNullOrWhiteSpace(Group.LastMessagePreview))
        {
            var sender = Group.MemberNames.Count > 0 ? Group.MemberNames[0] : Group.Name;
            _messages.Add((sender, Group.LastMessagePreview, IsUser: false, DateTimeOffset.UtcNow));
        }

        Workspace?.Changed += OnChanged;
        SafeArea?.SafeAreaChanged += OnSafeAreaChanged;
    }

    protected override void OnUnmount()
    {
        Workspace?.Changed -= OnChanged;
        SafeArea?.SafeAreaChanged -= OnSafeAreaChanged;
    }

    private void OnChanged() => MobileUiDispatcher.Post(() => { if (IsMounted) Invalidate(); });
    private void OnSafeAreaChanged(AwAUI.Platform.Thickness _) { if (IsMounted) Invalidate(); }

    public void SendDraft() => _ = SendDraftAsync();

    private async Task SendDraftAsync()
    {
        var text = _draft.Trim();
        if (text.Length == 0 || _sending) return;

        _sending = true;
        _error = null;
        _draft = string.Empty;
        _messages.Add(("You", text, IsUser: true, DateTimeOffset.UtcNow));
        Group.LastMessagePreview = text;
        if (IsMounted) Invalidate();

        try
        {
            var workspace = Workspace ?? MobileHost.Workspace;
            var targetSession = FindTargetBotSession();
            if (targetSession is not null)
            {
                var reply = await workspace.SendConversationMessageAsync(targetSession, text).ConfigureAwait(false);
                if (!reply.IsUser && !string.IsNullOrWhiteSpace(reply.Markdown))
                {
                    MobileUiDispatcher.Post(() =>
                    {
                        var responder = Group.MemberNames.Count > 0 ? Group.MemberNames[0] : Group.Name;
                        _messages.Add((responder, reply.Markdown, IsUser: false, reply.Timestamp));
                        Group.LastMessagePreview = reply.Markdown;
                        if (IsMounted) Invalidate();
                    });
                }
            }
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or TimeoutException)
        {
            MobileUiDispatcher.Post(() =>
            {
                _error = ex.Message;
                if (IsMounted) Invalidate();
            });
        }
        finally
        {
            MobileUiDispatcher.Post(() =>
            {
                _sending = false;
                if (IsMounted) Invalidate();
            });
        }
    }

    private RemoteSession? FindTargetBotSession()
    {
        foreach (var memberName in Group.MemberNames)
        {
            var bot = Group.Host.Bots.FirstOrDefault(b => string.Equals(b.Name, memberName, StringComparison.OrdinalIgnoreCase));
            if (bot?.Sessions.FirstOrDefault() is { } botSession)
            {
                return botSession;
            }
        }

        return Group.Host.Projects.SelectMany(static p => p.Sessions).FirstOrDefault(static s => s.IsGuiConversation);
    }

    protected override Node Build()
    {
        var memberChips = new List<Node>();
        foreach (var memberName in Group.MemberNames)
        {
            var capturedName = memberName;
            var matchedBot = Group.Host.Bots.FirstOrDefault(b =>
                string.Equals(b.Name, capturedName, StringComparison.OrdinalIgnoreCase));
            memberChips.Add(new MobileButton
            {
                Label = capturedName,
                Icon = ArcIcons.Users,
                Variant = MobileButtonVariant.Tinted,
                Class = "mob-chip",
                OnClick = _ =>
                {
                    if (matchedBot is not null)
                    {
                        Navigator?.ShowBot(matchedBot, BotDetailTab.Sessions);
                    }
                },
            });
        }

        var membersCard = new Div
        {
            Class = "mob-card",
            Children =
            [
                new Text(MobileLangResources.Get(MobileLangResourceKind.BotGroupsNewMembersLabel)) { Class = "mob-section-title" },
                new Div
                {
                    Class = "mob-row",
                    Style = "flex-wrap: wrap;",
                    Children = memberChips.Count > 0
                        ? [.. memberChips]
                        : [new Text(MobileLangResources.Get(MobileLangResourceKind.BotGroupsNewMembersEmpty)) { Class = "mob-card-muted" }],
                },
            ],
        };
        membersCard.Attributes["data-testid"] = "bot-group-members";

        var transcriptNodes = new List<Node>();
        if (_messages.Count == 0)
        {
            transcriptNodes.Add(new Div
            {
                Class = "mob-card",
                Children = [new Text(MobileLangResources.Get(MobileLangResourceKind.BotGroupsEmptyTranscript)) { Class = "mob-card-muted" }],
            });
        }
        else
        {
            foreach (var (sender, body, isUser, _) in _messages)
            {
                if (isUser)
                {
                    transcriptNodes.Add(new Div
                    {
                        Class = "mob-user-bubble",
                        Children = [new Text(body)],
                    });
                }
                else
                {
                    transcriptNodes.Add(new Div
                    {
                        Class = "mob-assistant-block",
                        Children =
                        [
                            new Text(sender) { Class = "mob-section-title" },
                            MobileMarkdownRenderer.Build(body),
                        ],
                    });
                }
            }
        }

        if (!string.IsNullOrWhiteSpace(_error))
        {
            transcriptNodes.Add(new Div
            {
                Class = "mob-card",
                Children = [new Text(_error) { Class = "mob-pill mob-pill-danger" }],
            });
        }

        var transcript = new Div
        {
            Class = "mob-col",
            Children = [.. transcriptNodes],
        };
        transcript.Attributes["data-testid"] = "bot-group-transcript";

        var composer = new Div
        {
            Class = "mob-composer",
            Children =
            [
                new Div
                {
                    Class = "mob-composer-row",
                    Children =
                    [
                        new Div
                        {
                            Class = "mob-col",
                            Children =
                            [
                                new TextField
                                {
                                    Placeholder = MobileLangResources.Get(MobileLangResourceKind.BotGroupsComposerPlaceholder),
                                    Value = _draft,
                                    ValueChanged = v =>
                                    {
                                        _draft = v;
                                        if (IsMounted) Invalidate();
                                    },
                                    OnSubmit = _ => SendDraft(),
                                },
                            ],
                        },
                        new IconButton
                        {
                            Icon = ArcIcons.ArrowUp,
                            Variant = IconButtonVariant.Filled,
                            AriaLabel = MobileLangResources.Get(MobileLangResourceKind.Send),
                            OnClick = _ => SendDraft(),
                        },
                    ],
                },
            ],
        };
        composer.Attributes["data-testid"] = "bot-group-composer";

        var subtitle = MobileLangResources.Format(
            MobileLangResourceKind.BotGroupsMembersCount,
            [Group.Host.Name, Group.MemberNames.Count]);

        return new Page
        {
            Title = Group.Name,
            SafeAreaTop = SafeArea?.Top ?? 0,
            SafeAreaBottom = SafeArea?.Bottom ?? 0,
            KeyboardSource = SafeArea?.KeyboardSource,
            Scrollable = true,
            Header = new Navbar
            {
                Title = Group.Name,
                Subtitle = subtitle,
                ShowBackButton = true,
                BackLabel = MobileLangResources.Get(MobileLangResourceKind.Back),
                OnBack = () => Navigator?.Back(),
            },
            Footer = composer,
            Children =
            [
                new Div
                {
                    Class = "mob-body",
                    Children = [membersCard, transcript],
                },
            ],
        };
    }
}
