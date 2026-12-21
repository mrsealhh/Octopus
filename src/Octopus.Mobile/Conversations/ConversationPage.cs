using System.ComponentModel;
using AwA.Arc;
using AwA.Arc.Mobile;
using AwAUI.UI;
using Octopus.App.Common.Mentions;
using Octopus.Mobile.Common;
using Octopus.Mobile.Hosts;
using Octopus.Mobile.Localization;
using Octopus.Mobile.Platform;
using Octopus.Mobile.Shell;
using Octopus.Mobile.Voice;
using Octopus.Mobile.Workspace;
using MobileButton = AwA.Arc.Mobile.Button;
using MobileButtonVariant = AwA.Arc.Mobile.ButtonVariant;

namespace Octopus.Mobile.Conversations;

/// <summary>
/// Mobile AI conversation stream:
/// - Attaches/detaches live ACP streams in <see cref="OnMount"/>/<see cref="OnUnmount"/>.
/// - Renders assistant turns via <see cref="AwA.Arc.Markdown"/> + <see cref="StreamMark.Mermaid.MermaidPlugin"/>.
/// - Displays collapsible tool steps, inline approval cards (#410-safe 2-column buttons), and interactive
///   <c>AskUserQuestion</c> option cards, plus a Stop/Cancel button during active turns.
/// - Composer supports <c>@</c> mention autocomplete (<see cref="MentionText"/>), <c>/</c> slash commands
///   (<see cref="SlashCommandText"/>), quoted excerpts (<see cref="QuoteText"/>), and async hold-to-talk voice bar.
/// </summary>
public sealed class ConversationPage : AwAUI.UI.Component
{
    private static readonly string[] BuiltInSlashCommands = ["/plan", "/compact", "/review", "/test", "/diff"];

    private string _draft = string.Empty;
    private string? _stagedQuote;
    private bool _voiceMode;
    private bool _stepsExpanded = true;
    private bool _attaching;
    private bool _cancelling;
    private string? _attachError;
    private CancellationTokenSource? _lifecycleCts;
    private readonly List<MentionToken> _mentions = [];
    private readonly Dictionary<(string EntryId, string FieldId), HashSet<string>> _questionSelections = [];
    private readonly Dictionary<(string EntryId, string FieldId), string> _questionFreeText = [];

    public required RemoteSession Session { get; set; }
    public IRemoteWorkspace? Workspace { get; set; }
    public MobileVoiceService? Voice { get; set; }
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

    public bool IsVoiceMode
    {
        get => _voiceMode;
        set
        {
            _voiceMode = value;
            if (IsMounted) Invalidate();
        }
    }

    public IReadOnlyList<string> ActiveAutocompleteSuggestions => ComputeSuggestions();

    protected override void OnMount()
    {
        var workspace = Workspace ?? MobileHost.Workspace;
        workspace.Changed += OnChanged;
        Session.PropertyChanged += OnSessionPropertyChanged;
        SafeArea?.SafeAreaChanged += OnSafeAreaChanged;
        MobileLangResources.LanguageChanged += OnLanguageChanged;

        _lifecycleCts = new CancellationTokenSource();
        _ = AttachAsync(workspace, _lifecycleCts.Token);
    }

    protected override void OnUnmount()
    {
        var workspace = Workspace ?? MobileHost.Workspace;
        workspace.Changed -= OnChanged;
        Session.PropertyChanged -= OnSessionPropertyChanged;
        SafeArea?.SafeAreaChanged -= OnSafeAreaChanged;
        MobileLangResources.LanguageChanged -= OnLanguageChanged;

        var cts = Interlocked.Exchange(ref _lifecycleCts, null);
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

        _ = DetachQuietlyAsync(workspace);
    }

    private void OnChanged() => MobileUiDispatcher.Post(() => { if (IsMounted) Invalidate(); });

    private void OnSessionPropertyChanged(object? sender, PropertyChangedEventArgs e) =>
        MobileUiDispatcher.Post(() => { if (IsMounted) Invalidate(); });

    private void OnSafeAreaChanged(AwAUI.Platform.Thickness _) { if (IsMounted) Invalidate(); }
    private void OnLanguageChanged(object? sender, string language) { if (IsMounted) Invalidate(); }

    private async Task AttachAsync(IRemoteWorkspace workspace, CancellationToken ct)
    {
        _attaching = true;
        _attachError = null;
        if (IsMounted) Invalidate();

        try
        {
            await workspace.AttachConversationAsync(Session, ct).ConfigureAwait(false);
            if (ct.IsCancellationRequested) return;

            MobileUiDispatcher.Post(() =>
            {
                if (!IsMounted || ct.IsCancellationRequested) return;
                _attaching = false;
                _attachError = null;
                Invalidate();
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
                _attaching = false;
                _attachError = ex.Message;
                Invalidate();
            });
        }
    }

    private async Task DetachQuietlyAsync(IRemoteWorkspace workspace)
    {
        try
        {
            await workspace.DetachConversationAsync(Session).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or OperationCanceledException or TimeoutException)
        {
        }
    }

    private async Task CancelTurnAsync(IRemoteWorkspace workspace)
    {
        if (_cancelling) return;
        _cancelling = true;
        if (IsMounted) Invalidate();

        try
        {
            await workspace.CancelConversationAsync(Session).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or OperationCanceledException or TimeoutException)
        {
            MobileUiDispatcher.Post(() =>
            {
                _attachError = ex.Message;
                if (IsMounted) Invalidate();
            });
        }
        finally
        {
            MobileUiDispatcher.Post(() =>
            {
                _cancelling = false;
                if (IsMounted) Invalidate();
            });
        }
    }

    public void StageQuote(string selection)
    {
        var normalized = QuoteText.Normalize(selection);
        _stagedQuote = normalized.Length > 0 ? normalized : null;
        if (IsMounted) Invalidate();
    }

    public void ApplySuggestion(string suggestion)
    {
        var spans = MentionText.Scan(_draft, _mentions);
        if (SlashCommandText.FindQuery(_draft, _draft.Length, spans) is { } slash)
        {
            var (text, _) = SlashCommandText.ApplyInsertion(_draft, _draft.Length, slash, suggestion);
            _draft = text;
        }
        else if (MentionText.FindQuery(_draft, _draft.Length, spans) is { } mention)
        {
            var tokenText = suggestion.StartsWith('@') ? suggestion : "@" + suggestion;
            var token = new MentionToken("agent", suggestion.TrimStart('@').ToLowerInvariant(), tokenText);
            _mentions.Add(token);
            _draft = _draft[..mention.Start] + tokenText + " " + _draft[mention.End..];
        }
        else
        {
            _draft = string.IsNullOrEmpty(_draft) ? suggestion + " " : _draft + " " + suggestion + " ";
        }
        if (IsMounted) Invalidate();
    }

    public void SendDraft()
    {
        var body = _draft.Trim();
        if (body.Length == 0 && string.IsNullOrEmpty(_stagedQuote)) return;

        var composed = string.IsNullOrEmpty(_stagedQuote)
            ? body
            : $"> {_stagedQuote.Replace("\n", "\n> ", StringComparison.Ordinal)}\n\n{body}";

        var workspace = Workspace ?? MobileHost.Workspace;
        _ = SendMessageSafeAsync(workspace, composed);
        _draft = string.Empty;
        _stagedQuote = null;
        _mentions.Clear();
        if (IsMounted) Invalidate();
    }

    private async Task SendMessageSafeAsync(IRemoteWorkspace workspace, string composed)
    {
        try
        {
            await workspace.SendConversationMessageAsync(Session, composed).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or TimeoutException)
        {
            MobileUiDispatcher.Post(() =>
            {
                _attachError = ex.Message;
                if (IsMounted) Invalidate();
            });
        }
    }

    protected override Node Build()
    {
        var workspace = Workspace ?? MobileHost.Workspace;
        var voice = Voice ?? MobileHost.Voice;
        var entries = workspace.GetConversationEntries(Session);

        var timelineNodes = new List<Node>();
        if (_attachError is not null)
        {
            timelineNodes.Add(new Div
            {
                Class = "mob-card",
                Children =
                [
                    new Text(_attachError) { Class = "mob-card-muted" },
                    new MobileButton
                    {
                        Label = MobileLangResources.Get(MobileLangResourceKind.ConversationReconnect),
                        Icon = ArcIcons.RefreshCw,
                        Variant = MobileButtonVariant.Tinted,
                        FullWidth = true,
                        Class = "mob-btn-stretch",
                        OnClick = ev =>
                        {
                            var token = _lifecycleCts?.Token ?? CancellationToken.None;
                            _ = AttachAsync(workspace, token);
                        },
                    },
                ],
            });
        }

        if (entries.Count == 0)
        {
            var emptyText = _attaching
                ? MobileLangResources.Get(MobileLangResourceKind.WorkspaceTaskLoading)
                : MobileLangResources.Get(MobileLangResourceKind.ConversationEmpty);
            timelineNodes.Add(new Div
            {
                Class = "mob-card",
                Children = [new Text(emptyText) { Class = "mob-card-muted" }],
            });
        }
        else
        {
            foreach (var entry in entries)
            {
                timelineNodes.Add(BuildEntry(workspace, entry));
            }
        }

        var footerNodes = new List<Node>();

        if (!string.IsNullOrEmpty(_stagedQuote))
        {
            footerNodes.Add(new Div
            {
                Class = "mob-step-row",
                Children =
                [
                    new Text($"> {_stagedQuote}") { Class = "mob-col" },
                    new IconButton
                    {
                        Icon = ArcIcons.X,
                        Variant = IconButtonVariant.Plain,
                        AriaLabel = MobileLangResources.Get(MobileLangResourceKind.Cancel),
                        OnClick = ev =>
                        {
                            _stagedQuote = null;
                            if (IsMounted) Invalidate();
                        },
                    },
                ],
            });
        }

        var suggestions = ComputeSuggestions();
        if (suggestions.Count > 0)
        {
            var items = new List<Node>();
            foreach (var suggestion in suggestions)
            {
                var captured = suggestion;
                items.Add(new MobileButton
                {
                    Label = captured,
                    Variant = MobileButtonVariant.Plain,
                    FullWidth = true,
                    Class = "mob-btn-stretch",
                    OnClick = _ => ApplySuggestion(captured),
                });
            }
            var ac = new Div { Class = "mob-autocomplete", Children = [.. items] };
            ac.Attributes["data-testid"] = "conversation-autocomplete";
            footerNodes.Add(ac);
        }

        var isWorking = Session.Activity == SessionActivity.Working;
        if (_voiceMode)
        {
            var listening = voice.State == VoiceCaptureState.Listening;
            var voiceLabel = listening
                ? (string.IsNullOrWhiteSpace(voice.PartialTranscript)
                    ? MobileLangResources.Get(MobileLangResourceKind.VoiceListening)
                    : voice.PartialTranscript)
                : MobileLangResources.Get(MobileLangResourceKind.VoiceHoldToTalk);

            var voiceRow = new List<Node>
            {
                new IconButton
                {
                    Icon = ArcIcons.Keyboard,
                    Variant = IconButtonVariant.Tinted,
                    AriaLabel = MobileLangResources.Get(MobileLangResourceKind.VoiceSwitchToKeyboard),
                    OnClick = ev =>
                    {
                        _voiceMode = false;
                        if (IsMounted) Invalidate();
                    },
                },
                new Div
                {
                    Class = "mob-col",
                    Children =
                    [
                        new MobileButton
                        {
                            Label = voiceLabel,
                            Icon = ArcIcons.Mic,
                            Variant = listening ? MobileButtonVariant.Filled : MobileButtonVariant.Tinted,
                            FullWidth = true,
                            Class = "mob-btn-stretch",
                            OnClick = _ => ToggleHoldToTalk(voice),
                        },
                    ],
                },
            };

            if (isWorking)
            {
                voiceRow.Add(BuildStopButton(workspace));
            }

            footerNodes.Add(new Div { Class = "mob-composer-row", Children = [.. voiceRow] });
        }
        else
        {
            var composerRow = new List<Node>
            {
                new IconButton
                {
                    Icon = ArcIcons.Mic,
                    Variant = IconButtonVariant.Plain,
                    AriaLabel = MobileLangResources.Get(MobileLangResourceKind.VoiceSwitchToVoice),
                    OnClick = ev =>
                    {
                        _voiceMode = true;
                        if (IsMounted) Invalidate();
                    },
                },
                new Div
                {
                    Class = "mob-col",
                    Children =
                    [
                        new TextField
                        {
                            Placeholder = MobileLangResources.Get(MobileLangResourceKind.ConversationPlaceholder),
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
            };

            if (isWorking)
            {
                composerRow.Add(BuildStopButton(workspace));
            }

            composerRow.Add(new IconButton
            {
                Icon = ArcIcons.ArrowUp,
                Variant = IconButtonVariant.Filled,
                AriaLabel = MobileLangResources.Get(MobileLangResourceKind.Send),
                OnClick = _ => SendDraft(),
            });

            footerNodes.Add(new Div { Class = "mob-composer-row", Children = [.. composerRow] });
        }

        var composer = new Div { Class = "mob-composer", Children = [.. footerNodes] };
        composer.Attributes["data-testid"] = "conversation-composer";

        return new Page
        {
            Title = Session.Title,
            SafeAreaTop = SafeArea?.Top ?? 0,
            SafeAreaBottom = SafeArea?.Bottom ?? 0,
            KeyboardSource = SafeArea?.KeyboardSource,
            Scrollable = true,
            Header = new Navbar
            {
                Title = Session.Title,
                Subtitle = $"{Session.Project.Name} · {Session.Subtitle ?? Session.AgentId}",
                ShowBackButton = true,
                BackLabel = MobileLangResources.Get(MobileLangResourceKind.Back),
                OnBack = () => Navigator?.Back(),
                Trailing = new Div
                {
                    Class = "mob-header-actions",
                    Children =
                    [
                        new IconButton
                        {
                            Icon = ArcIcons.Terminal,
                            Variant = IconButtonVariant.Plain,
                            AriaLabel = MobileLangResources.Get(MobileLangResourceKind.Terminal),
                            OnClick = _ => Navigator?.ShowTerminal(Session),
                        },
                        new IconButton
                        {
                            Icon = ArcIcons.Ellipsis,
                            Variant = IconButtonVariant.Plain,
                            AriaLabel = MobileLangResources.Get(MobileLangResourceKind.ConversationMode),
                            OnClick = _ => Navigator?.ShowSessionDetails(Session),
                        },
                    ],
                },
            },
            Footer = composer,
            Children = [new Div { Class = "mob-body", Children = [.. timelineNodes] }],
        };
    }

    private Node BuildStopButton(IRemoteWorkspace workspace)
    {
        var btn = new MobileButton
        {
            Label = MobileLangResources.Get(MobileLangResourceKind.ConversationStop),
            Icon = ArcIcons.Square,
            Variant = MobileButtonVariant.Tinted,
            Destructive = true,
            Disabled = _cancelling,
            Class = "mob-chip",
            OnClick = ev => _ = CancelTurnAsync(workspace),
        };
        var wrap = new Div { Children = [btn] };
        wrap.Attributes["data-testid"] = "conversation-cancel-btn";
        return wrap;
    }

    private Node BuildEntry(IRemoteWorkspace workspace, ConversationEntry entry)
    {
        if (entry.IsUser)
        {
            return new Div
            {
                Class = "mob-user-bubble",
                Children = [new Text(entry.Markdown)],
            };
        }

        var parts = new List<Node>();

        if (entry.Steps is { Count: > 0 })
        {
            parts.Add(new MobileButton
            {
                Label = $"{MobileLangResources.Get(MobileLangResourceKind.ConversationWorkArea)} ({entry.Steps.Count})",
                Variant = MobileButtonVariant.Plain,
                OnClick = ev =>
                {
                    _stepsExpanded = !_stepsExpanded;
                    if (IsMounted) Invalidate();
                },
            });

            if (_stepsExpanded)
            {
                foreach (var step in entry.Steps)
                {
                    parts.Add(new Div
                    {
                        Class = "mob-step-row",
                        Children =
                        [
                            new Text(step.Verb) { Style = "font-weight: 600;" },
                            new Text(step.Target) { Style = "font-family: var(--arc-font-mono);" },
                        ],
                    });
                }
            }
        }

        if (entry.Question is null && !string.IsNullOrEmpty(entry.Markdown))
        {
            parts.Add(MobileMarkdownRenderer.Build(entry.Markdown));
        }

        if (entry.Question is { } question)
        {
            parts.Add(BuildQuestionCard(workspace, question));
        }

        if (entry.Approval is { } approval)
        {
            if (approval.IsResolved)
            {
                parts.Add(new Div
                {
                    Class = "mob-step-row",
                    Children =
                    [
                        new Text($"{MobileLangResources.Get(MobileLangResourceKind.ConversationResolved)}: {approval.Resolution}"),
                    ],
                });
            }
            else
            {
                var approvalCard = new Div
                {
                    Class = "mob-perm-strip",
                    Children =
                    [
                        new Text(approval.Title) { Class = "mob-card-title" },
                        new Div { Class = "mob-code-view", Children = [new Text(approval.CommandSummary)] },
                        ActivityTabView.BuildTwoColumnActionButtons(
                            leftId: $"conv-deny-{approval.Id}",
                            leftLabel: MobileLangResources.Get(MobileLangResourceKind.Cancel),
                            leftVariant: MobileButtonVariant.Tinted,
                            leftDestructive: true,
                            leftClick: () => _ = workspace.ResolveApprovalAsync(approval, allow: false),
                            rightId: $"conv-allow-{approval.Id}",
                            rightLabel: MobileLangResources.Get(MobileLangResourceKind.ConversationSubmit),
                            rightVariant: MobileButtonVariant.Filled,
                            rightDestructive: false,
                            rightClick: () => _ = workspace.ResolveApprovalAsync(approval, allow: true)),
                    ],
                };
                approvalCard.Attributes["data-testid"] = $"conv-approval-{approval.Id}";
                parts.Add(approvalCard);
            }
        }

        return new Div { Class = "mob-assistant-block", Children = [.. parts] };
    }

    private Node BuildQuestionCard(IRemoteWorkspace workspace, ConversationQuestion question)
    {
        if (question.IsResolved)
        {
            return new Div
            {
                Class = "mob-step-row",
                Children =
                [
                    new Text($"{question.Title} — {MobileLangResources.Get(MobileLangResourceKind.ConversationResolved)}: {question.ResolvedSummary}"),
                ],
            };
        }

        var singleDirect = question.Fields.Count == 1 && !question.Fields[0].MultiSelect && !question.Fields[0].AllowFreeText;
        var cardChildren = new List<Node>
        {
            new Text(question.Title) { Class = "mob-card-title" },
        };

        foreach (var field in question.Fields)
        {
            var capturedField = field;
            if (!string.IsNullOrWhiteSpace(capturedField.Prompt))
            {
                cardChildren.Add(new Text(capturedField.Prompt) { Class = "mob-card-muted" });
            }

            var key = (question.EntryId, capturedField.Id);
            _questionSelections.TryGetValue(key, out var selectedSet);

            foreach (var choice in capturedField.Choices)
            {
                var capturedChoice = choice;
                var isSelected = selectedSet is not null && selectedSet.Contains(capturedChoice.Id);
                var label = string.IsNullOrWhiteSpace(capturedChoice.Detail)
                    ? capturedChoice.Label
                    : $"{capturedChoice.Label} — {capturedChoice.Detail}";

                cardChildren.Add(new MobileButton
                {
                    Label = label,
                    Variant = isSelected ? MobileButtonVariant.Filled : MobileButtonVariant.Tinted,
                    FullWidth = true,
                    Class = "mob-btn-stretch",
                    OnClick = ev =>
                    {
                        if (singleDirect)
                        {
                            var payload = new Dictionary<string, List<string>>(StringComparer.Ordinal)
                            {
                                [capturedField.Id] = [capturedChoice.Id],
                            };
                            _ = AnswerQuestionSafeAsync(workspace, question.EntryId, payload, null);
                            return;
                        }

                        if (!_questionSelections.TryGetValue(key, out var set))
                        {
                            set = new HashSet<string>(StringComparer.Ordinal);
                            _questionSelections[key] = set;
                        }

                        if (capturedField.MultiSelect)
                        {
                            if (!set.Add(capturedChoice.Id))
                            {
                                set.Remove(capturedChoice.Id);
                            }
                        }
                        else
                        {
                            set.Clear();
                            set.Add(capturedChoice.Id);
                        }

                        if (IsMounted) Invalidate();
                    },
                });
            }

            if (capturedField.AllowFreeText)
            {
                _questionFreeText.TryGetValue(key, out var currentText);
                cardChildren.Add(new TextField
                {
                    Placeholder = MobileLangResources.Get(MobileLangResourceKind.ReplyPlaceholder),
                    Value = currentText ?? string.Empty,
                    ValueChanged = v =>
                    {
                        _questionFreeText[key] = v;
                        if (IsMounted) Invalidate();
                    },
                });
            }
        }

        if (!singleDirect)
        {
            cardChildren.Add(new MobileButton
            {
                Label = MobileLangResources.Get(MobileLangResourceKind.ConversationSubmit),
                Variant = MobileButtonVariant.Filled,
                FullWidth = true,
                Class = "mob-btn-stretch",
                OnClick = _ => SubmitQuestion(workspace, question),
            });
        }

        var card = new Div
        {
            Class = "mob-perm-strip",
            Children = [.. cardChildren],
        };
        card.Attributes["data-testid"] = $"conv-question-{question.EntryId}";
        return card;
    }

    private void SubmitQuestion(IRemoteWorkspace workspace, ConversationQuestion question)
    {
        var answers = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        var freeText = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var field in question.Fields)
        {
            var key = (question.EntryId, field.Id);
            if (_questionSelections.TryGetValue(key, out var set) && set.Count > 0)
            {
                answers[field.Id] = [.. set];
            }
            if (_questionFreeText.TryGetValue(key, out var text) && !string.IsNullOrWhiteSpace(text))
            {
                freeText[field.Id] = text.Trim();
            }
        }

        _ = AnswerQuestionSafeAsync(workspace, question.EntryId, answers, freeText.Count > 0 ? freeText : null);
    }

    private async Task AnswerQuestionSafeAsync(
        IRemoteWorkspace workspace,
        string entryId,
        IReadOnlyDictionary<string, List<string>>? answers,
        IReadOnlyDictionary<string, string>? freeText)
    {
        try
        {
            await workspace.AnswerQuestionAsync(Session, entryId, answers, freeText).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or TimeoutException)
        {
            MobileUiDispatcher.Post(() =>
            {
                _attachError = ex.Message;
                if (IsMounted) Invalidate();
            });
        }
    }

    private IReadOnlyList<string> ComputeSuggestions()
    {
        if (string.IsNullOrEmpty(_draft)) return [];
        var spans = MentionText.Scan(_draft, _mentions);

        if (SlashCommandText.FindQuery(_draft, _draft.Length, spans) is { } slash)
        {
            return BuiltInSlashCommands
                .Where(c => c[1..].StartsWith(slash.Query, StringComparison.OrdinalIgnoreCase))
                .ToArray();
        }

        if (MentionText.FindQuery(_draft, _draft.Length, spans) is { } mention)
        {
            var candidates = Session.Project.Host.Agents.Select(static a => "@" + a.Name)
                .Concat(Session.Project.Sessions.Select(static s => "@" + s.Title))
                .Distinct(StringComparer.OrdinalIgnoreCase);

            return candidates
                .Where(c => c[1..].Contains(mention.Query, StringComparison.OrdinalIgnoreCase))
                .Take(5)
                .ToArray();
        }

        return [];
    }

    private void ToggleHoldToTalk(MobileVoiceService voice)
    {
        if (voice.State == VoiceCaptureState.Listening)
        {
            _ = FinishHoldToTalkAsync(voice);
        }
        else
        {
            voice.BeginHoldToTalk();
            if (IsMounted) Invalidate();
        }
    }

    private async Task FinishHoldToTalkAsync(MobileVoiceService voice)
    {
        var ct = _lifecycleCts?.Token ?? CancellationToken.None;
        try
        {
            var text = await voice.FinishHoldToTalkAsync(ct).ConfigureAwait(false);
            if (ct.IsCancellationRequested) return;

            MobileUiDispatcher.Post(() =>
            {
                if (!IsMounted || ct.IsCancellationRequested) return;
                if (!string.IsNullOrWhiteSpace(text))
                {
                    _draft = string.IsNullOrEmpty(_draft) ? text : _draft + " " + text;
                }
                Invalidate();
            });
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or TimeoutException)
        {
            MobileUiDispatcher.Post(() =>
            {
                if (!IsMounted) return;
                _attachError = ex.Message;
                Invalidate();
            });
        }
    }
}
