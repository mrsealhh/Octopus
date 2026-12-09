using System.Collections.Concurrent;
using Avalonia;
using Avalonia.Threading;
using Octopus.Agents;
using Octopus.Agents.Sessions;
using Octopus.Agents.Signals;
using Octopus.App.Common;
using Octopus.App.Services;
using Octopus.Core.Agents;
using Octopus.Core.Projects;

namespace Octopus.App.Activity;

public sealed class ItemActivityService : IItemActivityService, IDisposable
{
    private readonly IProjectService _projects;
    private readonly IAgentCatalog _catalog;
    private readonly IDisposable? _subscription;
    private readonly ConcurrentDictionary<string, ItemActivity> _activity = new(StringComparer.Ordinal);
    /// <summary>Whether the last title of the item carried a spinner: only a change of it counts as news.</summary>
    private readonly Dictionary<string, bool> _titleWorking = [];
    /// <summary>Items the session itself has named (a terminal title other than the agent's name, or a stored title).</summary>
    private readonly HashSet<string> _sessionNamed = [];
    /// <summary>Items titled after their first prompt, while the session has no name of its own.</summary>
    private readonly HashSet<string> _promptTitled = [];
    /// <summary>Last session/conversation id seen for each item, so switching sessions (/new, /resume) resets naming.</summary>
    private readonly Dictionary<string, string> _sessionIds = [];
    /// <summary>Items that switched away from their initial session in-place (so the old resumed title no longer applies).</summary>
    private readonly HashSet<string> _sessionSwitched = [];
    private readonly Dictionary<string, long> _titleReadAt = [];
    private readonly ISignalHub? _signals;
    private readonly Func<Bots.IBotService?>? _bots;

    public ItemActivityService(
        IProjectService projects,
        IAgentCatalog catalog,
        ISignalHub? signals = null,
        Func<Bots.IBotService?>? bots = null)
    {
        _signals = signals;
        _projects = projects;
        _catalog = catalog;
        _bots = bots;
        // Signals arrive on a background thread; drop empty-item and probe signals before marshalling to the UI thread.
        _subscription = signals?.Subscribe(null, null, signal =>
        {
            if (signal.ItemId.Length == 0 || signal.Channel.StartsWith("probe:", StringComparison.Ordinal)) return;
            UiContext.Run(() => OnSignal(signal));
        });
        _projects.Changed += OnProjectsChanged;
    }

    private ProjectItem? FindAnyItem(string itemId) =>
        _projects.FindItem(itemId) ?? _bots?.Invoke()?.FindItem(itemId);

    /// <summary>Whether the item is the tab on screen: the current project's active item or active bot chat.</summary>
    private bool IsViewed(string itemId)
    {
        if (_projects.FindProjectOf(itemId) is { } project)
        {
            return _projects.Current?.Id == project.Id && project.ActiveItemId == itemId;
        }
        if (_bots?.Invoke() is { } botService && botService.FindBotByChatId(itemId) is { } bot)
        {
            var chat = bot.Chats.FirstOrDefault(c => string.Equals(c.Id, itemId, StringComparison.Ordinal));
            if (chat is { Kind: Octopus.Core.Bots.BotChatKind.GroupMember })
            {
                return botService.IsBotMode
                    && string.Equals(botService.ActiveGroupId, chat.GroupId, StringComparison.Ordinal)
                    && string.Equals(botService.ActiveGroupThreadId, chat.GroupThreadId, StringComparison.Ordinal);
            }
            return botService.IsBotMode
                && botService.ActiveGroupId is null
                && botService.CurrentBot?.Id == bot.Id
                && botService.CurrentChat?.Id == itemId;
        }
        return false;
    }

    public event EventHandler<string>? Changed;
    public event EventHandler<string>? TurnCancelled;

    private static void RunOnUi(Action action)
    {
        if (Application.Current is null || Dispatcher.UIThread.CheckAccess())
        {
            action();
        }
        else
        {
            Dispatcher.UIThread.Post(action);
        }
    }

    public ItemActivity Of(string itemId) => _activity.GetValueOrDefault(itemId);

    public void ReportTitle(string itemId, string? rawTitle) => RunOnUi(() => ReportTitleCore(itemId, rawTitle));

    private void ReportTitleCore(string itemId, string? rawTitle)
    {
        var item = FindAnyItem(itemId);
        if (item is null || item.Kind is not (ProjectItemKind.Agent or ProjectItemKind.Terminal) || item.Surface == AgentSurface.Gui)
        {
            return;
        }
        var title = SessionTitle.Parse(rawTitle);
        if (title.Text.Length > 0)
        {
            // An agent repeats its own name ("✳ Claude Code") until it names the session; that must not undo a
            // title taken from the prompt or the transcript.
            var isAgentName = item.Kind == ProjectItemKind.Agent && AgentName(item) is { } name
                && string.Equals(title.Text, name, StringComparison.OrdinalIgnoreCase);
            if (!isAgentName)
            {
                _sessionNamed.Add(itemId);
            }
            if (!isAgentName || !(_sessionNamed.Contains(itemId) || _promptTitled.Contains(itemId) || HasResumedTitle(item)))
            {
                // The item's own title; a name the user gave (CustomTitle) still shows instead.
                SetItemTitle(itemId, title.Text);
            }
        }
        // The spinner changes frame about once a second: that is the same news every time.
        if (_titleWorking.GetValueOrDefault(itemId) != title.Working)
        {
            _titleWorking[itemId] = title.Working;
            Set(itemId, title.Working ? ItemActivity.Working : ItemActivity.Idle);
        }
    }

    public void ReportExit(string itemId) => RunOnUi(() =>
    {
        _titleWorking.Remove(itemId);
        _sessionNamed.Remove(itemId);
        _promptTitled.Remove(itemId);
        _sessionIds.Remove(itemId);
        _sessionSwitched.Remove(itemId);
        _titleReadAt.Remove(itemId);
        // A program that ended leaves nothing to look at, whatever it was doing.
        Set(itemId, ItemActivity.Idle, finished: false);
    });

    private string? AgentName(ProjectItem item) =>
        item.AgentId is { } id && _catalog.Find(id) is { Name.Length: > 0 } definition ? definition.Name : null;

    /// <summary>
    /// True when the tab was opened to resume a specific saved session and already carries that session's title (e.g.
    /// from the Sessions panel), while still running that same session.
    /// </summary>
    private bool HasResumedTitle(ProjectItem item) =>
        !_sessionSwitched.Contains(item.Id)
        && item.Launch?.SessionId is { Length: > 0 } launched
        && (!_sessionIds.TryGetValue(item.Id, out var current) || string.Equals(current, launched, StringComparison.Ordinal))
        && !SessionName.IsDefaultTitle(item.Title, AgentName(item), item.AgentId);

    private void SetItemTitle(string itemId, string title)
    {
        if (_bots?.Invoke()?.SetChatTitle(itemId, title) == true)
        {
            return;
        }
        _projects.SetItemTitle(itemId, title);
    }

    /// <summary>
    /// Names the session from a hook payload: the first prompt until the agent names it, then the agent's own name
    /// from its stored session data (transcript <c>ai-title</c> or Antigravity's <c>conversation_summaries.db</c>).
    /// Covers agents that do not set a terminal title and sessions the agent never names.
    /// </summary>
    private void NameFromPayload(ProjectItem item, AgentDefinition definition, AgentSignal signal, SignalStatus? status)
    {
        var payload = SessionName.ReadPayload(signal.Payload);
        var itemId = signal.ItemId;
        var dialect = string.IsNullOrEmpty(definition.Signals?.Dialect) ? definition.Id : definition.Signals.Dialect;
        var isAgy = string.Equals(dialect, AgySessionSource.Id, StringComparison.OrdinalIgnoreCase);

        // Switching to a different conversation in the same tab (e.g. /resume or /new) starts naming fresh.
        if (payload.SessionId is { Length: > 0 } sessionId)
        {
            var previous = _sessionIds.TryGetValue(itemId, out var seen) ? seen : item.Launch?.SessionId;
            if (previous is { Length: > 0 } && !string.Equals(previous, sessionId, StringComparison.Ordinal))
            {
                _sessionSwitched.Add(itemId);
                _sessionNamed.Remove(itemId);
                _promptTitled.Remove(itemId);
                _titleReadAt.Remove(itemId);
            }
            _sessionIds[itemId] = sessionId;
            // Persist the live session id so a restart resumes this exact conversation instead of guessing --continue.
            if (_bots?.Invoke()?.SetChatSessionId(itemId, sessionId, isAcp: false) != true)
            {
                _projects.SetItemSessionId(itemId, sessionId, isAcp: false);
            }
        }

        var rawPrompt = isAgy ? AgySessionSource.ExtractUserRequest(payload.Prompt) : payload.Prompt;
        if (!_sessionNamed.Contains(itemId) && !_promptTitled.Contains(itemId) && !HasResumedTitle(item)
            && SessionName.FromPrompt(rawPrompt) is { Length: > 0 } fromPrompt)
        {
            _promptTitled.Add(itemId);
            SetItemTitle(itemId, fromPrompt);
        }

        var canReadStored = isAgy
            ? payload.SessionId is { Length: > 0 } || payload.TranscriptPath is { Length: > 0 } || payload.ArtifactDirectoryPath is { Length: > 0 }
            : payload.TranscriptPath is { Length: > 0 };

        // The stored title is read once per finished turn (a new topic renames the session), and on any signal until
        // the session has a name.
        if (canReadStored && (status == SignalStatus.Done || !_sessionNamed.Contains(itemId)))
        {
            // Not on every signal (a status line comes every couple of seconds): at most one read per item per 20 s,
            // except at the end of a turn.
            var now = Environment.TickCount64;
            if (status != SignalStatus.Done && _titleReadAt.TryGetValue(itemId, out var last) && now - last < 20_000) return;
            _titleReadAt[itemId] = now;
            var expectedSessionId = payload.SessionId;
            _ = Task.Run(() => SessionName.ReadStoredTitle(dialect, payload)).ContinueWith(read =>
            {
                if (!read.IsCompletedSuccessfully) return;
                var stored = read.Result;
                if (stored.Title is null && stored.FallbackPrompt is null) return;
                UiContext.Run(() =>
                {
                    if (FindAnyItem(itemId) is not { } currentItem) return;
                    if (expectedSessionId is { Length: > 0 }
                        && _sessionIds.TryGetValue(itemId, out var current)
                        && !string.Equals(current, expectedSessionId, StringComparison.Ordinal))
                    {
                        return;
                    }
                    if (stored.Title is { Length: > 0 } aiTitle)
                    {
                        _sessionNamed.Add(itemId);
                        SetItemTitle(itemId, aiTitle);
                    }
                    else if (!_sessionNamed.Contains(itemId) && !_promptTitled.Contains(itemId) && !HasResumedTitle(currentItem)
                        && SessionName.FromPrompt(stored.FallbackPrompt) is { Length: > 0 } fallback)
                    {
                        _promptTitled.Add(itemId);
                        SetItemTitle(itemId, fallback);
                    }
                });
            }, TaskScheduler.Default);
        }
    }

    private void OnSignal(AgentSignal signal)
    {
        if (signal.ItemId.Length == 0
            || FindAnyItem(signal.ItemId) is not { } item
            || item.Surface == AgentSurface.Gui
            || _catalog.Find(signal.AgentId) is not { } definition)
        {
            return;
        }
        var status = SignalStatusMap.Resolve(definition, signal);
        // Remote cloud workflows and active teammates can keep the session busy (with a spinning terminal title) while
        // the main turn pauses; idle teammates and long-running cloud sessions stop the title spinner first.
        if (status == SignalStatus.Done
            && _titleWorking.GetValueOrDefault(signal.ItemId)
            && SignalBackgroundTasks.Read(signal.Payload).HasActiveDelegatedWork)
        {
            status = SignalStatus.Working;
        }
        NameFromPayload(item, definition, signal, status);
        switch (status)
        {
            case SignalStatus.Working: Set(signal.ItemId, ItemActivity.Working); break;
            case SignalStatus.Waiting: Set(signal.ItemId, ItemActivity.Waiting); break;
            case SignalStatus.Error: Set(signal.ItemId, ItemActivity.Error); break;
            case SignalStatus.Done: Set(signal.ItemId, ItemActivity.Idle); break;
        }
    }

    private void OnProjectsChanged(object? sender, ProjectChangedEventArgs e)
    {
        // Looking at a finished tab is what clears its mark: a tab chosen, or the project it is in.
        if (e.Kind == ProjectChangeKind.Active && e.Item is { } active)
        {
            MarkSeen(active.Id);
        }
        else if (e.Kind == ProjectChangeKind.CurrentProject && e.Project?.ActiveItemId is { } shown)
        {
            MarkSeen(shown);
        }
        // A removed item: forget it, so a tab reopened under the same id starts clean.
        if (e.Kind == ProjectChangeKind.Items && e.Item is { } item && FindAnyItem(item.Id) is null)
        {
            Forget(item.Id);
        }
        else if (e.Kind == ProjectChangeKind.Projects)
        {
            // A removed project's items go without an event each.
            var ids = _activity.Keys.Concat(_titleWorking.Keys).Concat(_sessionNamed).Concat(_promptTitled).Concat(_sessionIds.Keys).Concat(_titleReadAt.Keys)
                .Distinct().Where(id => FindAnyItem(id) is null).ToList();
            foreach (var id in ids) Forget(id);
        }
    }

    private void Forget(string itemId)
    {
        _titleWorking.Remove(itemId);
        _activity.TryRemove(itemId, out _);
        _sessionNamed.Remove(itemId);
        _promptTitled.Remove(itemId);
        _sessionIds.Remove(itemId);
        _sessionSwitched.Remove(itemId);
        _titleReadAt.Remove(itemId);
        _signals?.ForgetItem(itemId);
    }

    public void ReportRemote(string itemId, ItemActivity activity) => RunOnUi(() => Set(itemId, activity, touchActivity: false));

    public void ReportStatus(string itemId, ItemActivity activity) => RunOnUi(() => Set(itemId, activity));

    public void ReportCancelled(string itemId) => RunOnUi(() =>
    {
        TurnCancelled?.Invoke(this, itemId);
        _projects.RecordItemCompletion(itemId, DateTimeOffset.UtcNow, SessionOutcome.Cancelled);
        Set(itemId, ItemActivity.Idle, finished: false);
    });

    public void MarkSeen(string itemId) => RunOnUi(() =>
    {
        if (Of(itemId) == ItemActivity.Done)
        {
            Set(itemId, ItemActivity.Idle, finished: false);
        }
    });

    /// <param name="finished">Going from working/waiting to idle is a finished turn; completion is always recorded, while the unread dot only shows when off-screen.</param>
    private void Set(string itemId, ItemActivity activity, bool finished = true, bool touchActivity = true)
    {
        var before = Of(itemId);
        var now = DateTimeOffset.UtcNow;
        var recordedCompletion = false;
        if (finished && activity == ItemActivity.Idle)
        {
            // A repeated "idle" must not wipe the unread dot; finishing a turn from Working/Waiting always records completion.
            if (before == ItemActivity.Done) return;
            if (before is ItemActivity.Working or ItemActivity.Waiting)
            {
                if (touchActivity)
                {
                    _projects.RecordItemCompletion(itemId, now, SessionOutcome.Completed);
                    recordedCompletion = true;
                }
                if (!IsViewed(itemId))
                {
                    activity = ItemActivity.Done;
                }
            }
        }
        else if (touchActivity && activity == ItemActivity.Error && before != ItemActivity.Error)
        {
            _projects.RecordItemCompletion(itemId, now, SessionOutcome.Error);
            recordedCompletion = true;
        }
        if (before == activity)
        {
            return;
        }
        _activity[itemId] = activity;
        if (touchActivity && !recordedCompletion && activity is ItemActivity.Working or ItemActivity.Waiting or ItemActivity.Done)
        {
            _projects.TouchItemActivity(itemId, now);
        }
        Changed?.Invoke(this, itemId);
    }

    public void Dispose()
    {
        _subscription?.Dispose();
        _projects.Changed -= OnProjectsChanged;
    }
}
