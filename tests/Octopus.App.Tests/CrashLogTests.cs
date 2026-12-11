using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Octopus.App.Services;
using Xunit;

namespace Octopus.App.Tests;

public sealed class CrashLogTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "octopus-crashlog-tests-" + Guid.NewGuid().ToString("N"));

    public CrashLogTests() => CrashLog.ResetDeduplicationForTests();

    public void Dispose()
    {
        CrashLog.ResetDeduplicationForTests();
        if (Directory.Exists(_dir))
        {
            try { Directory.Delete(_dir, recursive: true); }
            catch { }
        }
    }

    [Fact]
    public void WriteCrash_WritesStructuredReportWithExceptionDetailsAndHResult()
    {
        Exception captured;
        try
        {
            throw new InvalidOperationException("broken UI state", new ArgumentException("bad arg"));
        }
        catch (Exception ex)
        {
            captured = ex;
        }

        var path = CrashLog.WriteCrash(
            "Dispatcher.UIThread",
            captured,
            isTerminating: true,
            directory: _dir,
            now: new DateTimeOffset(2026, 11, 24, 19, 44, 51, 678, TimeSpan.FromHours(8)));

        Assert.NotNull(path);
        Assert.True(File.Exists(path));
        Assert.StartsWith("crash-20261124-194451-678-", Path.GetFileName(path));

        var content = File.ReadAllText(path);
        Assert.Contains("Source: Dispatcher.UIThread", content);
        Assert.Contains("IsTerminating: True", content);
        Assert.Contains("ExceptionType: System.InvalidOperationException", content);
        Assert.Contains("HResult: 0x80131509", content);
        Assert.Contains("Message: broken UI state", content);
        Assert.Contains("System.ArgumentException: bad arg", content);
        Assert.Contains(nameof(WriteCrash_WritesStructuredReportWithExceptionDetailsAndHResult), content);
    }

    [Fact]
    public void WriteCrash_DeduplicatesSameExceptionInstance()
    {
        var ex = new InvalidOperationException("once");

        var first = CrashLog.WriteCrash("Dispatcher.UIThread", ex, isTerminating: true, directory: _dir);
        var second = CrashLog.WriteCrash("Main", ex, isTerminating: true, directory: _dir);
        var third = CrashLog.WriteCrash("AppDomain.UnhandledException", ex, isTerminating: true, directory: _dir);

        Assert.NotNull(first);
        Assert.Null(second);
        Assert.Null(third);
        Assert.Single(Directory.GetFiles(_dir, "crash-*.log"));
    }

    [Fact]
    public void WriteCrash_PrunesOldCrashFilesToLimit()
    {
        var start = new DateTimeOffset(2026, 11, 24, 10, 0, 0, TimeSpan.Zero);
        for (var i = 0; i < 25; i++)
        {
            var path = CrashLog.WriteCrash("Main", new InvalidOperationException($"err-{i}"), true, _dir, start.AddSeconds(i));
            Assert.NotNull(path);
        }

        var remaining = Directory.GetFiles(_dir, "crash-*.log");
        Assert.Equal(20, remaining.Length);
        Array.Sort(remaining, StringComparer.Ordinal);
        Assert.Contains("err-5", File.ReadAllText(remaining[0]));
        Assert.Contains("err-24", File.ReadAllText(remaining[^1]));
    }

    [Fact]
    public void WriteUnobserved_AppendsToUnobservedLog()
    {
        var p1 = CrashLog.WriteUnobserved(new InvalidOperationException("bg-1"), _dir);
        var p2 = CrashLog.WriteUnobserved(new IOException("bg-2"), _dir);

        Assert.NotNull(p1);
        Assert.Equal(p1, p2);
        var content = File.ReadAllText(p1);
        Assert.Contains("TaskScheduler.UnobservedTaskException", content);
        Assert.Contains("bg-1", content);
        Assert.Contains("bg-2", content);
    }

    [Fact]
    public void ResolveLogDirectory_DefaultsToDotOctopusLogsUnderHome()
    {
        var dir = CrashLog.ResolveLogDirectory(dataDirOverride: "", homeOverride: _dir);
        Assert.Equal(Path.Combine(_dir, ".octopus", "logs"), dir);
    }

    [Fact]
    public void ResolveLogDirectory_RespectsIsolatedDataDirOverride()
    {
        var dir = CrashLog.ResolveLogDirectory(_dir);
        Assert.Equal(Path.Combine(Path.GetFullPath(_dir), "logs"), dir);
    }

    [Fact]
    public void ShouldRecover_SwallowsOrdinaryUiExceptions()
    {
        Assert.True(CrashLog.ShouldRecover(new InvalidOperationException("handler bug")));
        Assert.True(CrashLog.ShouldRecover(new NullReferenceException()));
        Assert.True(CrashLog.ShouldRecover(new System.ComponentModel.Win32Exception(232, "ResizePseudoConsole failed")));
    }

    [Fact]
    public void ShouldRecover_LetsCorruptingExceptionsTerminate()
    {
        Assert.False(CrashLog.ShouldRecover(new OutOfMemoryException()));
        Assert.False(CrashLog.ShouldRecover(new AccessViolationException()));
    }

    /// <summary>
    /// A failure on every layout pass keeps the app alive (it used to end the process after 20 in 10 s); only its crash
    /// files are throttled, and the next one written says how many were skipped.
    /// </summary>
    [Fact]
    public void RepeatedRecoveredFailures_KeepRecovering_ButThrottleCrashFiles()
    {
        for (var i = 0; i < 20; i++)
        {
            Assert.True(CrashLog.TryTakeRecoveredLogSlot(1_000 + i, out var none));
            Assert.Equal(0, none);
        }
        for (var i = 0; i < 5; i++)
        {
            Assert.True(CrashLog.ShouldRecover(new InvalidOperationException()));
            Assert.False(CrashLog.TryTakeRecoveredLogSlot(1_100 + i, out _));
        }
        Assert.True(CrashLog.TryTakeRecoveredLogSlot(20_000, out var suppressed));
        Assert.Equal(5, suppressed);
    }

    [Fact]
    public void RunGuardedMainLoop_RecoversStrayCancellationAndOrdinaryExceptionsUntilShutdown()
    {
        using var cts = new CancellationTokenSource();
        var calls = 0;

        var exitCode = CrashLog.RunGuardedMainLoop(
            token =>
            {
                calls++;
                if (calls == 1) throw new TaskCanceledException("stray HTTP timeout");
                if (calls == 2) throw new InvalidOperationException("transient dispatcher bug");
                cts.Cancel();
                token.ThrowIfCancellationRequested();
            },
            cts.Token,
            source: "Octopus.Host.MainLoop",
            directory: _dir);

        Assert.Equal(0, exitCode);
        Assert.Equal(3, calls);
        var files = Directory.GetFiles(_dir, "crash-*.log");
        Assert.Equal(2, files.Length);
        var combined = string.Join("\n", files.Select(File.ReadAllText));
        Assert.Contains("stray HTTP timeout", combined);
        Assert.Contains("transient dispatcher bug", combined);
        Assert.Contains("Octopus.Host.MainLoop (recovered)", combined);
    }

    [Fact]
    public void RunGuardedMainLoop_TerminatesWithNonZeroExitOnFatalException()
    {
        using var cts = new CancellationTokenSource();
        var calls = 0;

        var exitCode = CrashLog.RunGuardedMainLoop(
            _ =>
            {
                calls++;
                throw new OutOfMemoryException("corrupted heap");
            },
            cts.Token,
            source: "Octopus.Host.MainLoop",
            directory: _dir);

        Assert.Equal(1, exitCode);
        Assert.Equal(1, calls);
        var file = Assert.Single(Directory.GetFiles(_dir, "crash-*.log"));
        var content = File.ReadAllText(file);
        Assert.Contains("IsTerminating: True", content);
        Assert.Contains("corrupted heap", content);
    }

    private sealed class ThrowOnceArrangeControl : Control
    {
        public bool ShouldThrow { get; set; } = true;
        public int ArrangeCount { get; private set; }

        protected override Size ArrangeOverride(Size finalSize)
        {
            ArrangeCount++;
            if (ShouldThrow)
            {
                ShouldThrow = false;
                throw new InvalidOperationException("simulated arrange failure");
            }
            return base.ArrangeOverride(finalSize);
        }
    }

    [AvaloniaFact]
    public void TryUnstickLayoutManager_ResumesLayoutAfterArrangeException()
    {
        var control = new ThrowOnceArrangeControl { ShouldThrow = false };
        var sibling1 = new Border { Width = 100, Height = 20 };
        var sibling2 = new Border { Width = 100, Height = 20 };
        var panel = new StackPanel { Children = { sibling1, sibling2, control } };
        var window = new Window { Width = 400, Height = 300, Content = panel };
        window.Show();
        Frames.Pump();
        var baseline = control.ArrangeCount;
        Assert.True(baseline >= 1);

        // Trigger a layout pass that throws inside ArrangeOverride, leaving LayoutManager._queued stuck true.
        control.ShouldThrow = true;
        control.InvalidateArrange();
        Assert.Throws<InvalidOperationException>(Frames.Pump);
        Assert.Equal(baseline + 1, control.ArrangeCount);

        // Before unsticking, Avalonia's LayoutManager drops invalidations even from unrelated healthy controls
        // because _queued stayed true when the exception bypassed the end of ExecuteLayoutPass().
        sibling1.Width = 140;
        Frames.Pump();
        Assert.Equal(100, sibling1.Bounds.Width);

        // After unsticking, subsequent invalidations schedule and execute layout passes again (draining sibling1 too).
        Assert.True(CrashLog.TryUnstickLayoutManager(window));
        sibling2.Width = 180;
        sibling2.Height = 40;
        Frames.Pump();
        Assert.Equal(140, sibling1.Bounds.Width);
        Assert.Equal(180, sibling2.Bounds.Width);
        Assert.True(control.ArrangeCount > baseline + 1);
        window.Close();
    }
}
