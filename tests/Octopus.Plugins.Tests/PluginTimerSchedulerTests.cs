using System.Collections.Concurrent;
using Octopus.Core.Plugins;
using Octopus.Plugins.Manifests;
using Octopus.Plugins.Runtime;
using Octopus.Plugins.Runtime.Modules;
using Xunit;

namespace Octopus.Plugins.Tests;

public sealed class PluginTimerSchedulerTests
{
    [Fact]
    public void Fast_control_notify_parses_timer_and_cancel_without_dom()
    {
        Assert.True(FastControlNotify.TryParse("timer.set", """{"id":42,"ms":250,"repeat":true}""", out var setCmd));
        Assert.True(setCmd is TimerSetOp(42, 250, true));

        Assert.True(FastControlNotify.TryParse("timer.clear", """{"id":42}""", out var clearCmd));
        Assert.True(clearCmd is TimerClearOp(42));

        Assert.True(FastControlNotify.TryParse("request.cancel", """{"id":99}""", out var cancelCmd));
        Assert.True(cancelCmd is RequestCancelOp(99));

        Assert.True(FastControlNotify.TryParse("timer.set", """{"ms":50}""", out var missingId));
        Assert.True(missingId is null);

        Assert.False(FastControlNotify.TryParse("events.subscribe", """{"key":"k"}""", out var ignored));
        Assert.True(ignored is null);
    }

    [Fact]
    public async Task Shared_timer_scheduler_fires_oneshot_repeat_and_respects_clear()
    {
        var fired = new ConcurrentQueue<long>();
        var warnings = new ConcurrentQueue<string>();
        using var scheduler = new PluginTimerScheduler(fired.Enqueue, warnings.Enqueue);

        scheduler.Set(1, 20, repeat: false);
        scheduler.Set(2, 25, repeat: true);
        scheduler.Set(3, 30, repeat: false);
        Assert.Equal(3, scheduler.ActiveCount);

        Assert.True(scheduler.Clear(3));
        Assert.Equal(2, scheduler.ActiveCount);

        var deadline = DateTime.UtcNow.AddSeconds(3);
        while (DateTime.UtcNow < deadline && fired.Count(id => id == 2) < 2)
        {
            await Task.Delay(15, TestContext.Current.CancellationToken);
        }

        scheduler.ClearAll();
        Assert.Equal(0, scheduler.ActiveCount);
        Assert.Empty(warnings);

        var snapshot = fired.ToArray();
        Assert.Equal(1, snapshot.Count(id => id == 1));
        Assert.True(snapshot.Count(id => id == 2) >= 2);
        Assert.DoesNotContain(3L, snapshot);
    }

    [Fact]
    public void Shared_timer_scheduler_enforces_active_timer_cap()
    {
        var warnings = new List<string>();
        using var scheduler = new PluginTimerScheduler(_ => { }, warnings.Add);

        for (var i = 1; i <= PluginTimerScheduler.MaxActiveTimers; i++)
        {
            scheduler.Set(i, 60_000, repeat: false);
        }
        Assert.Equal(PluginTimerScheduler.MaxActiveTimers, scheduler.ActiveCount);
        Assert.Empty(warnings);

        // Replacing an existing id stays within cap.
        scheduler.Set(1, 60_000, repeat: false);
        Assert.Empty(warnings);

        // Adding beyond cap warns and ignores.
        scheduler.Set(PluginTimerScheduler.MaxActiveTimers + 1, 60_000, repeat: false);
        Assert.Equal(PluginTimerScheduler.MaxActiveTimers, scheduler.ActiveCount);
        Assert.Single(warnings);
    }

    [Fact]
    public async Task Background_throttling_slows_short_repeating_timers_but_not_oneshots_and_restores_on_foreground()
    {
        var fired = new ConcurrentQueue<long>();
        using var scheduler = new PluginTimerScheduler(fired.Enqueue, _ => { });

        scheduler.SetBackgroundThrottled(true);
        Assert.True(scheduler.IsBackgroundThrottled);

        // One-shot timer is never throttled even while backgrounded.
        scheduler.Set(1, 20, repeat: false);
        // Short repeating timer (25ms) is throttled to >= 1000ms while backgrounded.
        scheduler.Set(2, 25, repeat: true);

        // One-shot timer is never throttled even while backgrounded; poll cleanly before the 1000ms throttled repeat.
        var oneShotDeadline = DateTime.UtcNow.AddMilliseconds(600);
        while (DateTime.UtcNow < oneShotDeadline && !fired.Contains(1L))
        {
            await Task.Delay(15, TestContext.Current.CancellationToken);
        }
        var bgSnapshot = fired.ToArray();
        Assert.Contains(1L, bgSnapshot);
        Assert.DoesNotContain(2L, bgSnapshot);

        // Returning to foreground immediately pulls the throttled repeating timer back to 25ms cadence.
        scheduler.SetBackgroundThrottled(false);
        Assert.False(scheduler.IsBackgroundThrottled);

        var deadline = DateTime.UtcNow.AddSeconds(2);
        while (DateTime.UtcNow < deadline && !fired.Contains(2L))
        {
            await Task.Delay(15, TestContext.Current.CancellationToken);
        }
        Assert.Contains(2L, fired.ToArray());
    }

    [Fact]
    public void Extended_lazy_activations_and_host_capabilities_are_accepted()
    {
        var json = Package.Manifest("acme.lazy", """
            "activation": ["onComposer", "onIndicator:acme.lazy.ind", "onPanel:acme.lazy.panel", "onView:acme.lazy.view"]
            """);
        var result = PluginManifestReader.Parse(json, null, PluginSource.File);
        Assert.True(result.IsValid);
        Assert.Empty(result.Issues);
        Assert.Equal(4, result.Manifest!.Activation.Count);

        Assert.Contains("effects.composerSnow", EnvModule.HostCapabilities);
        Assert.Contains("events.coalesced", EnvModule.HostCapabilities);
        Assert.Contains("timers.backgroundThrottling", EnvModule.HostCapabilities);
    }
}
