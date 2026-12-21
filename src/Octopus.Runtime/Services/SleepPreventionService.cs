using Octopus.Agents.Subagents;
using Octopus.App.Activity;
using Octopus.App.Bots;
using Octopus.App.Services;
using Octopus.Core.Bots;
using Octopus.Core.Projects;
using Octopus.Core.Settings;
using Octopus.Platform;
using Octopus.Storage;

namespace Octopus.Runtime.Services;

/// <summary>
/// Coordinates OS idle-sleep inhibition according to <see cref="PowerSettings.PreventSleep"/>:
/// <list type="bullet">
/// <item><see cref="PreventSleepModes.Off"/>: never inhibit sleep.</item>
/// <item><see cref="PreventSleepModes.On"/>: inhibit idle sleep continuously while Octopus is running.</item>
/// <item><see cref="PreventSleepModes.Agent"/>: inhibit idle sleep while any local agent, subagent, or bot chat is actively working.</item>
/// </list>
/// </summary>
public sealed class SleepPreventionService : IDisposable
{
    internal const string AlwaysReason = "Octopus is configured to prevent idle sleep";
    internal const string AgentWorkingReason = "Octopus agent is actively working";

    private readonly ISleepInhibitor _inhibitor;
    private readonly ISettingsStore _settings;
    private readonly IItemActivityService _activity;
    private readonly IProjectService _projects;
    private readonly ISubagentService? _subagents;
    private readonly Func<IBotService?>? _botsFactory;

    private readonly object _inhibitorGate = new();
    private IBotService? _bots;
    private bool _started;
    private bool _disposed;
    private int _pending;
    private int _draining;

    public SleepPreventionService(
        ISleepInhibitor inhibitor,
        ISettingsStore settings,
        IItemActivityService activity,
        IProjectService projects,
        ISubagentService? subagents = null,
        Func<IBotService?>? bots = null)
    {
        _inhibitor = inhibitor;
        _settings = settings;
        _activity = activity;
        _projects = projects;
        _subagents = subagents;
        _botsFactory = bots;
    }

    public bool IsInhibiting => _inhibitor.IsActive;

    public void Start()
    {
        IBotService? resolvedBots;
        lock (_inhibitorGate)
        {
            if (_disposed || _started)
            {
                return;
            }
            _started = true;
        }

        _settings.Changed += OnSettingsChanged;
        _activity.Changed += OnActivityChanged;
        _projects.Changed += OnProjectsChanged;
        _subagents?.Changed += OnSubagentsChanged;
        resolvedBots = _botsFactory?.Invoke();
        resolvedBots?.Changed += OnBotsChanged;

        bool disposedDuringStart;
        lock (_inhibitorGate)
        {
            disposedDuringStart = _disposed;
            if (!disposedDuringStart)
            {
                _bots = resolvedBots;
            }
        }

        if (disposedDuringStart)
        {
            Unsubscribe(resolvedBots);
            return;
        }

        Refresh();
    }

    /// <summary>Re-evaluates the current settings and active agent state and updates the OS sleep inhibitor.</summary>
    public void Refresh()
    {
        Interlocked.Exchange(ref _pending, 1);
        // Project, subagent, and bot collections are UI-thread-affine on desktop; marshal before reading them.
        HostDispatcher.Run(Drain);
    }

    public void Dispose()
    {
        IBotService? botsToUnsubscribe;
        lock (_inhibitorGate)
        {
            if (_disposed)
            {
                return;
            }
            _disposed = true;
            botsToUnsubscribe = _bots;
            _bots = null;
            _inhibitor.SetActive(false);
        }

        Unsubscribe(botsToUnsubscribe);
    }

    private void Unsubscribe(IBotService? botsToUnsubscribe)
    {
        _settings.Changed -= OnSettingsChanged;
        _activity.Changed -= OnActivityChanged;
        _projects.Changed -= OnProjectsChanged;
        _subagents?.Changed -= OnSubagentsChanged;
        botsToUnsubscribe?.Changed -= OnBotsChanged;
    }

    private void OnSettingsChanged(object? sender, EventArgs e) => Refresh();

    private void OnActivityChanged(object? sender, string itemId)
    {
        if (_settings.Current.Power.EffectivePreventSleep() == PreventSleepModes.Agent)
        {
            Refresh();
        }
    }

    private void OnProjectsChanged(object? sender, ProjectChangedEventArgs e)
    {
        if (_settings.Current.Power.EffectivePreventSleep() == PreventSleepModes.Agent)
        {
            Refresh();
        }
    }

    private void OnSubagentsChanged(object? sender, string itemId)
    {
        if (_settings.Current.Power.EffectivePreventSleep() == PreventSleepModes.Agent)
        {
            Refresh();
        }
    }

    private void OnBotsChanged(object? sender, BotChangedEventArgs e)
    {
        if (_settings.Current.Power.EffectivePreventSleep() == PreventSleepModes.Agent)
        {
            Refresh();
        }
    }

    private void Drain()
    {
        if (Interlocked.Exchange(ref _draining, 1) != 0)
        {
            return;
        }

        try
        {
            while (Interlocked.Exchange(ref _pending, 0) != 0)
            {
                var (shouldInhibit, reason) = EvaluateDesiredState();
                lock (_inhibitorGate)
                {
                    if (_disposed)
                    {
                        _inhibitor.SetActive(false);
                        return;
                    }
                    _inhibitor.SetActive(shouldInhibit, reason);
                }
            }
        }
        finally
        {
            Volatile.Write(ref _draining, 0);
            if (Volatile.Read(ref _pending) != 0)
            {
                bool disposed;
                lock (_inhibitorGate)
                {
                    disposed = _disposed;
                }
                if (!disposed)
                {
                    Drain();
                }
            }
        }
    }

    private (bool ShouldInhibit, string? Reason) EvaluateDesiredState()
    {
        var mode = _settings.Current.Power.EffectivePreventSleep();
        return mode switch
        {
            PreventSleepModes.On => (true, AlwaysReason),
            PreventSleepModes.Agent => HasWorkingLocalAgent() ? (true, AgentWorkingReason) : (false, null),
            _ => (false, null),
        };
    }

    private bool HasWorkingLocalAgent()
    {
        foreach (var project in _projects.Projects)
        {
            // Projects on another Octopus host run their agents there; this computer can still sleep.
            if (ProjectLocation.IsOnRemoteHost(project))
            {
                continue;
            }
            foreach (var item in project.Items)
            {
                if (_activity.Of(item.Id) == ItemActivity.Working)
                {
                    return true;
                }
                if (_subagents is not null)
                {
                    foreach (var run in _subagents.Of(item.Id))
                    {
                        if (run.State == SubagentState.Running)
                        {
                            return true;
                        }
                    }
                }
            }
        }

        var bots = _bots ?? _botsFactory?.Invoke();
        if (bots is not null)
        {
            foreach (var bot in bots.Bots)
            {
                // Bots hosted on another Octopus machine run there; only local bots should keep this computer awake.
                if (!string.IsNullOrWhiteSpace(bot.HostDeviceKey)
                    && !string.Equals(bot.HostDeviceKey, "local", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
                foreach (var chat in bot.Chats)
                {
                    if (chat.Status == BotChatStatus.Working || _activity.Of(chat.Id) == ItemActivity.Working)
                    {
                        return true;
                    }
                }
            }
        }

        return false;
    }
}
