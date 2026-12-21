using System.Collections.Concurrent;
using System.Diagnostics;
using System.Security;

namespace Octopus.FileSystem.Tests;

public class FolderBrowserTests
{
    [Fact]
    public async Task Local_browser_lists_only_directories_sorted_naturally_and_marks_existing_projects()
    {
        using var t = new TempTree();
        t.File("README.md");
        t.Dir("item10");
        var item2 = t.Dir("item2");
        t.Dir("Alpha");
        t.Dir(".hidden");

        var browser = new LocalFolderBrowser("Local", () => [new FolderBrowseProject("Item 2", item2)]);
        var page = await browser.BrowseAsync(t.Root, cancellationToken: TestContext.Current.CancellationToken);

        var expected = new[] { "Alpha", "item2", "item10", ".hidden" }.OrderBy(x => x, NaturalStringComparer.Instance).ToArray();
        Assert.Equal(expected, page.Entries.Select(e => e.Name).ToArray());
        Assert.DoesNotContain(page.Entries, e => e.Name == "README.md");
        Assert.True(page.Entries.Single(e => e.Name == ".hidden").IsHidden);
        Assert.True(page.Entries.Single(e => e.Name == "item2").IsExistingProject);
        Assert.False(page.Entries.Single(e => e.Name == "Alpha").IsExistingProject);
        Assert.NotNull(page.ParentPath);
        Assert.NotEmpty(page.Roots);
    }

    [Fact]
    public async Task Local_browser_falls_back_to_nearest_existing_ancestor_when_requested()
    {
        using var t = new TempTree();
        var existing = t.Dir("code");
        var missing = Path.Combine(existing, "not-yet", "deeper");

        var browser = new LocalFolderBrowser("Local");
        await Assert.ThrowsAsync<DirectoryNotFoundException>(() => browser.BrowseAsync(missing, fallbackToParent: false, cancellationToken: TestContext.Current.CancellationToken));

        var page = await browser.BrowseAsync(missing, fallbackToParent: true, cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(Path.TrimEndingDirectorySeparator(Path.GetFullPath(existing)), page.CurrentPath);
    }

    [Fact]
    public async Task Local_browser_creates_folders_and_rejects_invalid_or_duplicate_names()
    {
        using var t = new TempTree();
        var browser = new LocalFolderBrowser("Local");

        var created = await browser.CreateFolderAsync(t.Root, "my-project", TestContext.Current.CancellationToken);
        Assert.True(Directory.Exists(created));
        Assert.Equal("my-project", Path.GetFileName(created));

        await Assert.ThrowsAsync<IOException>(() => browser.CreateFolderAsync(t.Root, "my-project", TestContext.Current.CancellationToken));
        await Assert.ThrowsAsync<ArgumentException>(() => browser.CreateFolderAsync(t.Root, "../escape", TestContext.Current.CancellationToken));
        await Assert.ThrowsAsync<ArgumentException>(() => browser.CreateFolderAsync(t.Root, "a/b", TestContext.Current.CancellationToken));
        await Assert.ThrowsAsync<ArgumentException>(() => browser.CreateFolderAsync(t.Root, "   ", TestContext.Current.CancellationToken));
    }

    [Fact]
    public void Breadcrumb_splits_unix_windows_and_unc_paths()
    {
        var unix = FolderBrowserPaths.SplitBreadcrumb("/Users/token/code", "/");
        Assert.Equal([("/", "/"), ("Users", "/Users"), ("token", "/Users/token"), ("code", "/Users/token/code")],
            unix.Select(s => (s.Label, s.FullPath)).ToArray());

        var win = FolderBrowserPaths.SplitBreadcrumb(@"C:\Users\token\code", @"\");
        Assert.Equal([("C:", @"C:\"), ("Users", @"C:\Users"), ("token", @"C:\Users\token"), ("code", @"C:\Users\token\code")],
            win.Select(s => (s.Label, s.FullPath)).ToArray());

        var winRoot = FolderBrowserPaths.SplitBreadcrumb(@"D:\", @"\");
        Assert.Equal([("D:", @"D:\")], winRoot.Select(s => (s.Label, s.FullPath)).ToArray());

        var unc = FolderBrowserPaths.SplitBreadcrumb(@"\\nas\share\projects", @"\");
        Assert.Equal([(@"\\nas\share", @"\\nas\share"), ("projects", @"\\nas\share\projects")],
            unc.Select(s => (s.Label, s.FullPath)).ToArray());

        Assert.Empty(FolderBrowserPaths.SplitBreadcrumb("", @"\"));
    }

    [Fact]
    public async Task Windows_drive_enumerator_does_not_block_on_hung_drive_and_reuses_inflight_probe()
    {
        using var gate = new ManualResetEventSlim(false);
        using var healthyDone = new CountdownEvent(2);
        var clock = new ManualTimeProvider();
        var probeCounts = new ConcurrentDictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        WindowsDriveCandidate[] candidates =
        [
            new(@"C:\", DriveType.Fixed),
            new(@"D:\", DriveType.CDRom),
            new(@"Z:\", DriveType.Network),
            new(@"E:\", DriveType.Removable),
        ];

        var enumerator = new WindowsDriveRootEnumerator(
            () => candidates,
            candidate =>
            {
                probeCounts.AddOrUpdate(candidate.RootPath, 1, static (_, c) => c + 1);
                switch (candidate.RootPath)
                {
                    case @"C:\":
                        healthyDone.Signal();
                        return new WindowsDriveProbeResult(true, "Windows");
                    case @"D:\":
                        healthyDone.Signal();
                        return new WindowsDriveProbeResult(false, null);
                    default:
                        return WaitThenUnready(gate);
                }
            },
            probeTimeout: TimeSpan.FromSeconds(5),
            cacheTtl: TimeSpan.FromSeconds(15),
            timeProvider: clock);

        try
        {
            var enumTask = enumerator.EnumerateAsync(TestContext.Current.CancellationToken);
            // Wait until both fast probes have completed and the timeout timer is armed before advancing the fake clock,
            // so slow CI thread-pool scheduling can never cause C:\ or D:\ to miss the deadline.
            Assert.True(healthyDone.Wait(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken));
            await clock.WaitForTimerAsync(TestContext.Current.CancellationToken);
            await clock.WaitForTimestampCallsAsync(2, TestContext.Current.CancellationToken);
            clock.Advance(TimeSpan.FromSeconds(5));

            var first = await enumTask;
            Assert.Equal([("C: (Windows)", @"C:\"), ("Z:", @"Z:\")], first.Select(e => (e.Name, e.Path)).ToArray());

            // Subsequent navigation while Z:\ is still hung must return immediately without spawning duplicate probes.
            var sw = Stopwatch.StartNew();
            var second = await enumerator.EnumerateAsync(TestContext.Current.CancellationToken);
            sw.Stop();

            Assert.Equal([("C: (Windows)", @"C:\"), ("Z:", @"Z:\")], second.Select(e => (e.Name, e.Path)).ToArray());
            Assert.Equal(1, probeCounts[@"Z:\"]);
            Assert.Equal(1, probeCounts[@"C:\"]);
            Assert.True(sw.Elapsed < TimeSpan.FromSeconds(2), $"Expected immediate fallback while hung probe is in flight, got {sw.Elapsed}.");
        }
        finally
        {
            gate.Set();
        }
    }

    [Fact]
    public async Task Windows_drive_enumerator_isolates_security_and_unexpected_probe_exceptions()
    {
        var clock = new ManualTimeProvider();
        WindowsDriveCandidate[] candidates =
        [
            new(@"C:\", DriveType.Fixed),
            new(@"X:\", DriveType.Network),
            new(@"Y:\", DriveType.Fixed),
        ];

        var enumerator = new WindowsDriveRootEnumerator(
            () => candidates,
            static candidate => candidate.RootPath switch
            {
                @"C:\" => new WindowsDriveProbeResult(true, "OS"),
                @"X:\" => throw new SecurityException("Access denied by policy."),
                _ => throw new InvalidOperationException("Driver fault."),
            },
            probeTimeout: TimeSpan.FromSeconds(5),
            cacheTtl: TimeSpan.FromSeconds(15),
            timeProvider: clock);

        var roots = await enumerator.EnumerateAsync(TestContext.Current.CancellationToken);
        var only = Assert.Single(roots);
        Assert.Equal("C: (OS)", only.Name);
        Assert.Equal(@"C:\", only.Path);
    }

    private static WindowsDriveProbeResult WaitThenUnready(ManualResetEventSlim gate)
    {
        gate.Wait(TimeSpan.FromSeconds(10));
        return new WindowsDriveProbeResult(false, null);
    }

    private sealed class ManualTimeProvider : TimeProvider
    {
        private readonly Lock _gate = new();
        private readonly List<ManualTimer> _timers = [];
        private readonly TaskCompletionSource _timerCreated = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private long _timestamp = 1_000_000;
        private int _timestampCalls;

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public override long GetTimestamp()
        {
            Interlocked.Increment(ref _timestampCalls);
            return Volatile.Read(ref _timestamp);
        }

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var dueAt = dueTime == Timeout.InfiniteTimeSpan ? long.MaxValue : Volatile.Read(ref _timestamp) + dueTime.Ticks;
            var timer = new ManualTimer(this, callback, state, dueAt);
            lock (_gate)
            {
                if (dueTime != Timeout.InfiniteTimeSpan)
                {
                    _timers.Add(timer);
                    _timerCreated.TrySetResult();
                }
            }
            return timer;
        }

        public async Task WaitForTimerAsync(CancellationToken ct)
        {
            await _timerCreated.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);
        }

        public async Task WaitForTimestampCallsAsync(int count, CancellationToken ct)
        {
            var deadline = Stopwatch.StartNew();
            while (Volatile.Read(ref _timestampCalls) < count && deadline.Elapsed < TimeSpan.FromSeconds(10))
            {
                await Task.Delay(1, ct);
            }
        }

        public void Advance(TimeSpan delta)
        {
            var now = Interlocked.Add(ref _timestamp, delta.Ticks);
            List<ManualTimer> due = [];
            lock (_gate)
            {
                for (var i = _timers.Count - 1; i >= 0; i--)
                {
                    if (_timers[i].DueAt <= now)
                    {
                        due.Add(_timers[i]);
                        _timers.RemoveAt(i);
                    }
                }
            }
            foreach (var timer in due)
            {
                timer.Fire();
            }
        }

        private void Remove(ManualTimer timer)
        {
            lock (_gate) _timers.Remove(timer);
        }

        private sealed class ManualTimer(ManualTimeProvider owner, TimerCallback callback, object? state, long dueAt) : ITimer
        {
            public long DueAt { get; private set; } = dueAt;

            public void Fire() => callback(state);

            public bool Change(TimeSpan dueTime, TimeSpan period)
            {
                DueAt = dueTime == Timeout.InfiniteTimeSpan ? long.MaxValue : Volatile.Read(ref owner._timestamp) + dueTime.Ticks;
                return true;
            }

            public void Dispose() => owner.Remove(this);
            public ValueTask DisposeAsync()
            {
                Dispose();
                return ValueTask.CompletedTask;
            }
        }
    }
}
