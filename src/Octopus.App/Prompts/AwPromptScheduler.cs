using System.Globalization;
using Octopus.Core.Settings;
using Octopus.Storage;

namespace Octopus.App.Prompts;

/// <summary>
/// Non-intrusive idle scheduler for the bottom-right CoWork binding and GitHub Star reminder pills.
/// Evaluates persisted snooze/dismiss timestamps and local usage thresholds from <see cref="ISettingsStore"/>
/// and fires at most one prompt per live desktop session (never firing in headless or test hosts).
/// </summary>
public sealed class AwPromptScheduler : IDisposable
{
    public static readonly TimeSpan DefaultInitialDelay = TimeSpan.FromSeconds(45);
    public static readonly TimeSpan DefaultIdleThreshold = TimeSpan.FromSeconds(15);
    public static readonly TimeSpan DefaultPollInterval = TimeSpan.FromSeconds(10);

    private readonly ISettingsStore _settings;
    private readonly bool _isLiveDesktop;
    private readonly Action _onPresentStarPrompt;
    private readonly Action _onPresentCoWorkPrompt;
    private readonly Func<bool>? _isBlocked;
    private readonly Func<bool>? _isAccountSignedIn;
    private readonly Func<string?>? _getAccountId;
    private readonly Func<bool>? _isCoWorkAvailableUnbound;
    private readonly Action<Action>? _dispatchUi;
    private readonly TimeProvider _timeProvider;
    private readonly TimeSpan _initialDelay;
    private readonly TimeSpan _idleThreshold;
    private readonly TimeSpan _pollInterval;
    private readonly Lock _gate = new();

    private CancellationTokenSource? _cts;
    private DateTimeOffset _startedAtUtc;
    private DateTimeOffset _lastUserInputUtc;
    private bool _started;
    private bool _presentedInThisRun;
    private bool _disposed;

    public AwPromptScheduler(
        ISettingsStore settings,
        bool isLiveDesktop,
        Action onPresentStarPrompt,
        Action onPresentCoWorkPrompt,
        Func<bool>? isBlocked = null,
        Func<bool>? isAccountSignedIn = null,
        Func<string?>? getAccountId = null,
        Func<bool>? isCoWorkAvailableUnbound = null,
        Action<Action>? dispatchUi = null,
        TimeProvider? timeProvider = null,
        TimeSpan? initialDelay = null,
        TimeSpan? idleThreshold = null,
        TimeSpan? pollInterval = null)
    {
        _settings = settings ?? throw new ArgumentNullException(nameof(settings));
        _isLiveDesktop = isLiveDesktop;
        _onPresentStarPrompt = onPresentStarPrompt ?? throw new ArgumentNullException(nameof(onPresentStarPrompt));
        _onPresentCoWorkPrompt = onPresentCoWorkPrompt ?? throw new ArgumentNullException(nameof(onPresentCoWorkPrompt));
        _isBlocked = isBlocked;
        _isAccountSignedIn = isAccountSignedIn;
        _getAccountId = getAccountId;
        _isCoWorkAvailableUnbound = isCoWorkAvailableUnbound;
        _dispatchUi = dispatchUi;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _initialDelay = initialDelay ?? DefaultInitialDelay;
        _idleThreshold = idleThreshold ?? DefaultIdleThreshold;
        _pollInterval = pollInterval ?? DefaultPollInterval;

        var now = _timeProvider.GetUtcNow();
        _startedAtUtc = now;
        _lastUserInputUtc = now;
    }

    public bool HasPresentedInThisRun => Volatile.Read(ref _presentedInThisRun);

    /// <summary>Starts daily activity recording and the background idle monitor when running on a live desktop.</summary>
    public void Start()
    {
        CancellationToken token;
        lock (_gate)
        {
            if (_disposed || _started || !_isLiveDesktop)
            {
                return;
            }

            _started = true;
            var now = _timeProvider.GetUtcNow();
            _startedAtUtc = now;
            _lastUserInputUtc = now;
            _cts = new CancellationTokenSource();
            token = _cts.Token;
        }

        RecordActiveDay();
        _ = Task.Run(() => RunLoopAsync(token), CancellationToken.None);
    }

    /// <summary>Records recent keyboard or pointer activity so prompts wait for an idle window.</summary>
    public void NotifyUserInput()
    {
        if (_disposed)
        {
            return;
        }

        lock (_gate)
        {
            _lastUserInputUtc = _timeProvider.GetUtcNow();
        }
    }

    /// <summary>Records local daily usage (<see cref="StarPromptSettings.FirstSeenUtc"/> and distinct active days).</summary>
    public void RecordActiveDay()
    {
        if (_disposed)
        {
            return;
        }

        var now = _timeProvider.GetUtcNow();
        var today = _timeProvider.GetLocalNow().ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        var current = _settings.Current.StarPrompt;

        if (current.FirstSeenUtc is not null && string.Equals(current.LastActiveDate, today, StringComparison.Ordinal))
        {
            return;
        }

        _settings.Update(s =>
        {
            s.StarPrompt ??= new StarPromptSettings();
            s.StarPrompt.FirstSeenUtc ??= now;
            if (!string.Equals(s.StarPrompt.LastActiveDate, today, StringComparison.Ordinal))
            {
                s.StarPrompt.LastActiveDate = today;
                s.StarPrompt.ActiveDaysCount++;
            }
        });
    }

    /// <summary>Increments the local completed-agent-turn counter used for Star prompt eligibility.</summary>
    public void RecordCompletedTurn()
    {
        if (_disposed)
        {
            return;
        }

        _settings.Update(s =>
        {
            s.StarPrompt ??= new StarPromptSettings();
            s.StarPrompt.CompletedAgentTurns++;
        });
    }

    /// <summary>Increments the local session-start counter used for Star prompt eligibility.</summary>
    public void RecordSessionStart()
    {
        if (_disposed)
        {
            return;
        }

        _settings.Update(s =>
        {
            s.StarPrompt ??= new StarPromptSettings();
            s.StarPrompt.SessionStartCount++;
        });
    }

    /// <summary>Evaluates whether the CoWork binding reminder is currently eligible to show.</summary>
    public bool IsCoWorkPromptEligible(DateTimeOffset nowUtc)
    {
        if (_disposed || !_isLiveDesktop || Volatile.Read(ref _presentedInThisRun))
        {
            return false;
        }

        if (_isAccountSignedIn?.Invoke() != true)
        {
            return false;
        }

        if (_isCoWorkAvailableUnbound?.Invoke() != true)
        {
            return false;
        }

        var state = _settings.Current.CoWorkPrompt;
        var currentAccountId = _getAccountId?.Invoke();
        var sameAccount = string.IsNullOrWhiteSpace(state.AccountId)
            || string.IsNullOrWhiteSpace(currentAccountId)
            || string.Equals(state.AccountId, currentAccountId, StringComparison.Ordinal);

        if (sameAccount)
        {
            if (state.DismissedForever || state.PromptCount >= CoWorkPromptSettings.DefaultMaxPromptCount)
            {
                return false;
            }

            if (state.SnoozeUntilUtc is { } snoozeUntil && nowUtc < snoozeUntil)
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>Evaluates whether the GitHub Star reminder is currently eligible to show.</summary>
    public bool IsStarPromptEligible(DateTimeOffset nowUtc)
    {
        if (_disposed || !_isLiveDesktop || Volatile.Read(ref _presentedInThisRun))
        {
            return false;
        }

        var state = _settings.Current.StarPrompt;
        if (state.Starred || state.DismissedForever || state.PromptCount >= StarPromptSettings.DefaultMaxPromptCount)
        {
            return false;
        }

        if (state.SnoozeUntilUtc is { } snoozeUntil && nowUtc < snoozeUntil)
        {
            return false;
        }

        if (state.FirstSeenUtc is not { } firstSeen
            || nowUtc - firstSeen < TimeSpan.FromDays(StarPromptSettings.DefaultMinInstallDays))
        {
            return false;
        }

        if (state.ActiveDaysCount < StarPromptSettings.DefaultMinActiveDays)
        {
            return false;
        }

        var meetsUsageThreshold = state.CompletedAgentTurns >= StarPromptSettings.DefaultMinCompletedTurns
            || state.SessionStartCount >= StarPromptSettings.DefaultMinSessionStarts;
        return meetsUsageThreshold;
    }

    /// <summary>Evaluates eligibility and idle thresholds once, triggering at most one prompt if clear.</summary>
    public bool TryEvaluateAndPresent()
    {
        if (_disposed || !_isLiveDesktop || Volatile.Read(ref _presentedInThisRun))
        {
            return false;
        }

        var now = _timeProvider.GetUtcNow();
        DateTimeOffset startedAt;
        DateTimeOffset lastInput;
        lock (_gate)
        {
            if (_disposed || _presentedInThisRun)
            {
                return false;
            }

            startedAt = _startedAtUtc;
            lastInput = _lastUserInputUtc;
        }

        if (now - startedAt < _initialDelay || now - lastInput < _idleThreshold)
        {
            return false;
        }

        if (_isBlocked?.Invoke() == true)
        {
            return false;
        }

        if (IsCoWorkPromptEligible(now))
        {
            return PresentOnce(_onPresentCoWorkPrompt);
        }

        if (IsStarPromptEligible(now))
        {
            return PresentOnce(_onPresentStarPrompt);
        }

        return false;
    }

    public void Dispose()
    {
        CancellationTokenSource? cts;
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            cts = _cts;
            _cts = null;
        }

        if (cts is not null)
        {
            try
            {
                cts.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }
            finally
            {
                cts.Dispose();
            }
        }
    }

    private bool PresentOnce(Action presentAction)
    {
        lock (_gate)
        {
            if (_disposed || _presentedInThisRun)
            {
                return false;
            }

            _presentedInThisRun = true;
        }

        if (_dispatchUi is not null)
        {
            _dispatchUi(() =>
            {
                if (!_disposed && _isBlocked?.Invoke() != true)
                {
                    presentAction();
                }
            });
        }
        else
        {
            presentAction();
        }

        return true;
    }

    private async Task RunLoopAsync(CancellationToken cancellationToken)
    {
        try
        {
            if (_initialDelay > TimeSpan.Zero)
            {
                await Task.Delay(_initialDelay, _timeProvider, cancellationToken).ConfigureAwait(false);
            }

            if (TryEvaluateAndPresent())
            {
                return;
            }

            var interval = _pollInterval > TimeSpan.Zero ? _pollInterval : DefaultPollInterval;
            using var timer = new PeriodicTimer(interval, _timeProvider);
            while (await timer.WaitForNextTickAsync(cancellationToken).ConfigureAwait(false))
            {
                if (_disposed || Volatile.Read(ref _presentedInThisRun))
                {
                    return;
                }

                if (TryEvaluateAndPresent())
                {
                    return;
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (ObjectDisposedException)
        {
        }
    }
}
