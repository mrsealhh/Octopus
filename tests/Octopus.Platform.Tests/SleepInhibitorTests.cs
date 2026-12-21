using Microsoft.Extensions.DependencyInjection;
using Octopus.Platform.Linux;
using Octopus.Platform.MacOS;
using Octopus.Platform.Unix;
using Octopus.Platform.Windows;

namespace Octopus.Platform.Tests;

public sealed class SleepInhibitorTests
{
    // ------------------------------------------------------------------ DI registration

    [Fact]
    public void All_platform_registrations_register_ISleepInhibitor()
    {
        var mac = new ServiceCollection().AddMacOSPlatform().BuildServiceProvider();
        var win = new ServiceCollection().AddWindowsPlatform().BuildServiceProvider();
        var linux = new ServiceCollection().AddLinuxPlatform().BuildServiceProvider();

        Assert.IsType<MacSleepInhibitor>(mac.GetRequiredService<ISleepInhibitor>());
        Assert.IsType<WindowsSleepInhibitor>(win.GetRequiredService<ISleepInhibitor>());
        Assert.IsType<LinuxSleepInhibitor>(linux.GetRequiredService<ISleepInhibitor>());
    }

    // ------------------------------------------------------------------ macOS

    [Fact]
    public void Mac_inhibitor_acquires_swaps_releases_and_disposes_cleanly()
    {
        var backend = new FakeMacPowerBackend();
        using var inhibitor = new MacSleepInhibitor(backend);

        Assert.True(inhibitor.IsSupported);
        Assert.False(inhibitor.IsActive);

        Assert.True(inhibitor.SetActive(true, "Agent working"));
        Assert.True(inhibitor.IsActive);
        Assert.Single(backend.Created);
        Assert.Equal(MacSleepInhibitor.AssertionTypePreventUserIdleSystemSleep, backend.Created[0].Type);
        Assert.Equal("Agent working", backend.Created[0].Reason);

        // Idempotent call with identical reason does not create a second assertion.
        Assert.True(inhibitor.SetActive(true, "Agent working"));
        Assert.Single(backend.Created);
        Assert.Empty(backend.Released);

        // Changing reason creates replacement before releasing previous (no uninhibited gap).
        Assert.True(inhibitor.SetActive(true, "Always awake"));
        Assert.Equal(2, backend.Created.Count);
        Assert.Equal([1u], backend.Released);
        Assert.True(inhibitor.IsActive);

        // Release clears active assertion.
        Assert.True(inhibitor.SetActive(false));
        Assert.False(inhibitor.IsActive);
        Assert.Equal([1u, 2u], backend.Released);

        // Re-acquire and dispose releases automatically.
        Assert.True(inhibitor.SetActive(true));
        Assert.True(inhibitor.IsActive);
        inhibitor.Dispose();
        Assert.False(inhibitor.IsActive);
        Assert.Equal([1u, 2u, 3u], backend.Released);
    }

    [Fact]
    public void Mac_inhibitor_returns_false_when_backend_unavailable()
    {
        var backend = new FakeMacPowerBackend { IsAvailable = false };
        using var inhibitor = new MacSleepInhibitor(backend);

        Assert.False(inhibitor.IsSupported);
        Assert.False(inhibitor.SetActive(true));
        Assert.False(inhibitor.IsActive);
        Assert.True(inhibitor.SetActive(false));
    }

    [Fact]
    public void Mac_live_IOKit_assertion_acquires_and_releases_on_macOS()
    {
        if (!OperatingSystem.IsMacOS())
        {
            return;
        }

        using var inhibitor = new MacSleepInhibitor();
        Assert.True(inhibitor.IsSupported);
        Assert.True(inhibitor.SetActive(true, "Octopus unit test sleep assertion"));
        Assert.True(inhibitor.IsActive);
        Assert.True(inhibitor.SetActive(false));
        Assert.False(inhibitor.IsActive);
    }

    // ------------------------------------------------------------------ Windows

    [Fact]
    public void Windows_inhibitor_sets_system_and_execution_requests_and_clears_both_on_release()
    {
        var backend = new FakeWindowsPowerBackend();
        using var inhibitor = new WindowsSleepInhibitor(backend);

        Assert.True(inhibitor.IsSupported);
        Assert.False(inhibitor.IsActive);

        Assert.True(inhibitor.SetActive(true, "Agent working"));
        Assert.True(inhibitor.IsActive);
        Assert.Single(backend.CreatedReasons);
        Assert.Equal("Agent working", backend.CreatedReasons[0]);
        Assert.Equal(
            [(new IntPtr(1), WindowsSleepInhibitor.PowerRequestSystemRequired), (new IntPtr(1), WindowsSleepInhibitor.PowerRequestExecutionRequired)],
            backend.SetCalls);

        // Idempotent with same reason.
        Assert.True(inhibitor.SetActive(true, "Agent working"));
        Assert.Single(backend.CreatedReasons);

        // Updating reason creates handle #2 then clears and closes handle #1.
        Assert.True(inhibitor.SetActive(true, "Always awake"));
        Assert.Equal(2, backend.CreatedReasons.Count);
        Assert.Equal([new IntPtr(1)], backend.ClosedHandles);
        Assert.True(inhibitor.IsActive);

        // Release clears both request types and closes handle #2.
        Assert.True(inhibitor.SetActive(false));
        Assert.False(inhibitor.IsActive);
        Assert.Equal([new IntPtr(1), new IntPtr(2)], backend.ClosedHandles);
        Assert.Equal(4, backend.ClearCalls.Count);
    }

    [Fact]
    public void Windows_inhibitor_succeeds_when_only_SystemRequired_is_supported_and_cleans_handle_if_both_fail()
    {
        var systemOnly = new FakeWindowsPowerBackend { AllowExecutionRequest = false };
        using (var inhibitor = new WindowsSleepInhibitor(systemOnly))
        {
            Assert.True(inhibitor.SetActive(true, "Legacy S3"));
            Assert.True(inhibitor.IsActive);
            Assert.True(inhibitor.SetActive(false));
            Assert.Equal([(new IntPtr(1), WindowsSleepInhibitor.PowerRequestSystemRequired)], systemOnly.ClearCalls);
            Assert.Equal([new IntPtr(1)], systemOnly.ClosedHandles);
        }

        var bothFail = new FakeWindowsPowerBackend { AllowSystemRequest = false, AllowExecutionRequest = false };
        using (var inhibitor = new WindowsSleepInhibitor(bothFail))
        {
            Assert.False(inhibitor.SetActive(true));
            Assert.False(inhibitor.IsActive);
            Assert.Equal([new IntPtr(1)], bothFail.ClosedHandles);
        }
    }

    // ------------------------------------------------------------------ Linux

    [Fact]
    public void Linux_inhibitor_orders_candidates_by_desktop_environment_and_falls_back_on_failure()
    {
        var locator = new FakeExecutableLocator(new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["cat"] = "/usr/bin/cat",
            ["systemd-inhibit"] = "/usr/bin/systemd-inhibit",
            ["gnome-session-inhibit"] = "/usr/bin/gnome-session-inhibit",
            ["kde-inhibit"] = "/usr/bin/kde-inhibit",
        });

        var gnomeCandidates = new LinuxSleepInhibitor(locator, new FakeLinuxStarter(), "ubuntu:GNOME").BuildCandidates("Working");
        Assert.Equal(
            ["/usr/bin/gnome-session-inhibit", "/usr/bin/systemd-inhibit", "/usr/bin/kde-inhibit"],
            gnomeCandidates.Select(c => c.Executable));
        Assert.Contains("--inhibit", gnomeCandidates[0].Arguments);
        Assert.Contains("suspend", gnomeCandidates[0].Arguments);
        Assert.Equal("/usr/bin/cat", gnomeCandidates[0].Arguments[^1]);

        var kdeCandidates = new LinuxSleepInhibitor(locator, new FakeLinuxStarter(), "KDE").BuildCandidates("Working");
        Assert.Equal(
            ["/usr/bin/kde-inhibit", "/usr/bin/systemd-inhibit", "/usr/bin/gnome-session-inhibit"],
            kdeCandidates.Select(c => c.Executable));
        Assert.Equal(["--power", "/usr/bin/cat"], kdeCandidates[0].Arguments);

        var genericCandidates = new LinuxSleepInhibitor(locator, new FakeLinuxStarter(), "sway").BuildCandidates("Working");
        Assert.Equal(
            ["/usr/bin/systemd-inhibit", "/usr/bin/gnome-session-inhibit", "/usr/bin/kde-inhibit"],
            genericCandidates.Select(c => c.Executable));
        Assert.Equal(
            ["--what=idle", "--who=Octopus", "--why=Working", "--mode=block", "/usr/bin/cat"],
            genericCandidates[0].Arguments);

        // If preferred GNOME inhibitor exits immediately, fall back to systemd-inhibit.
        var starter = new FakeLinuxStarter
        {
            FailExecutables = { "/usr/bin/gnome-session-inhibit" },
        };
        using var inhibitor = new LinuxSleepInhibitor(locator, starter, "GNOME");
        Assert.True(inhibitor.IsSupported);
        Assert.True(inhibitor.SetActive(true, "Agent working"));
        Assert.True(inhibitor.IsActive);
        Assert.Equal(["/usr/bin/gnome-session-inhibit", "/usr/bin/systemd-inhibit"], starter.Started.Select(s => s.Executable));

        Assert.True(inhibitor.SetActive(false));
        Assert.False(inhibitor.IsActive);
        Assert.All(starter.Processes, p => Assert.True(p.Disposed));
    }

    [Fact]
    public void Linux_inhibitor_is_unsupported_without_cat_or_inhibitor_binaries()
    {
        var noInhibitor = new FakeExecutableLocator(new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["cat"] = "/usr/bin/cat",
        });
        using var a = new LinuxSleepInhibitor(noInhibitor, new FakeLinuxStarter(), "");
        Assert.False(a.IsSupported);
        Assert.False(a.SetActive(true));

        var noCat = new FakeExecutableLocator(new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["systemd-inhibit"] = "/usr/bin/systemd-inhibit",
        });
        using var b = new LinuxSleepInhibitor(noCat, new FakeLinuxStarter(), "");
        Assert.False(b.IsSupported);
        Assert.False(b.SetActive(true));
    }

    [Fact]
    public void Linux_inhibitor_resolves_executables_with_real_UnixExecutableLocator_and_non_empty_PATH()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        var tempDir = Directory.CreateTempSubdirectory("octopus-linux-sleep-test-");
        try
        {
            var fakeCat = Path.Combine(tempDir.FullName, "cat");
            var fakeSystemd = Path.Combine(tempDir.FullName, "systemd-inhibit");
            File.WriteAllText(fakeCat, "#!/bin/sh\n");
            File.WriteAllText(fakeSystemd, "#!/bin/sh\n");
            File.SetUnixFileMode(fakeCat, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            File.SetUnixFileMode(fakeSystemd, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

            var starter = new FakeLinuxStarter();
            using var inhibitor = new LinuxSleepInhibitor(
                new UnixExecutableLocator(),
                starter,
                desktopEnvironment: "sway",
                pathOverride: tempDir.FullName);

            Assert.True(inhibitor.IsSupported);
            Assert.True(inhibitor.SetActive(true, "Long agent run"));
            Assert.True(inhibitor.IsActive);
            Assert.Single(starter.Started);
            Assert.Equal(fakeSystemd, starter.Started[0].Executable);
            Assert.Equal(fakeCat, starter.Started[0].Arguments[^1]);
        }
        finally
        {
            try { tempDir.Delete(recursive: true); } catch (IOException) { }
        }
    }

    // ------------------------------------------------------------------ Fakes

    private sealed class FakeMacPowerBackend : MacSleepInhibitor.IMacPowerAssertionBackend
    {
        private uint _nextId;
        public bool IsAvailable { get; set; } = true;
        public List<(string Type, string Reason, uint Id)> Created { get; } = [];
        public List<uint> Released { get; } = [];

        public bool TryCreate(string assertionType, string reason, out uint assertionId)
        {
            if (!IsAvailable)
            {
                assertionId = 0;
                return false;
            }
            assertionId = ++_nextId;
            Created.Add((assertionType, reason, assertionId));
            return true;
        }

        public bool Release(uint assertionId)
        {
            Released.Add(assertionId);
            return true;
        }
    }

    private sealed class FakeWindowsPowerBackend : WindowsSleepInhibitor.IWindowsPowerRequestBackend
    {
        private nint _nextHandle;
        public bool IsAvailable { get; set; } = true;
        public bool AllowSystemRequest { get; set; } = true;
        public bool AllowExecutionRequest { get; set; } = true;
        public List<string> CreatedReasons { get; } = [];
        public List<(IntPtr Handle, int Type)> SetCalls { get; } = [];
        public List<(IntPtr Handle, int Type)> ClearCalls { get; } = [];
        public List<IntPtr> ClosedHandles { get; } = [];

        public IntPtr CreateRequest(string reason)
        {
            if (!IsAvailable)
            {
                return IntPtr.Zero;
            }
            CreatedReasons.Add(reason);
            return new IntPtr(++_nextHandle);
        }

        public bool SetRequest(IntPtr handle, int requestType)
        {
            SetCalls.Add((handle, requestType));
            return requestType switch
            {
                WindowsSleepInhibitor.PowerRequestSystemRequired => AllowSystemRequest,
                WindowsSleepInhibitor.PowerRequestExecutionRequired => AllowExecutionRequest,
                _ => false,
            };
        }

        public bool ClearRequest(IntPtr handle, int requestType)
        {
            ClearCalls.Add((handle, requestType));
            return true;
        }

        public bool CloseHandle(IntPtr handle)
        {
            ClosedHandles.Add(handle);
            return true;
        }
    }

    private sealed class FakeExecutableLocator(Dictionary<string, string> binaries) : IExecutableLocator
    {
        public IReadOnlyList<string> FindAll(string name, string? pathVariable) =>
            !string.IsNullOrWhiteSpace(pathVariable) && binaries.TryGetValue(name, out var path) ? [path] : [];
    }

    private sealed class FakeLinuxStarter : LinuxSleepInhibitor.ILinuxInhibitorProcessStarter
    {
        public HashSet<string> FailExecutables { get; } = new(StringComparer.Ordinal);
        public List<(string Executable, IReadOnlyList<string> Arguments)> Started { get; } = [];
        public List<FakeLinuxProcess> Processes { get; } = [];

        public LinuxSleepInhibitor.ILinuxInhibitorProcess? TryStart(string executable, IReadOnlyList<string> arguments)
        {
            Started.Add((executable, arguments));
            var process = new FakeLinuxProcess { HasExited = FailExecutables.Contains(executable) };
            Processes.Add(process);
            return process;
        }
    }

    private sealed class FakeLinuxProcess : LinuxSleepInhibitor.ILinuxInhibitorProcess
    {
        public bool HasExited { get; set; }
        public bool Disposed { get; private set; }

        public void StopAndDispose(int gracefulTimeoutMs)
        {
            HasExited = true;
            Disposed = true;
        }
    }
}
