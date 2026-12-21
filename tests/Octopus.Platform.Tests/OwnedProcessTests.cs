using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace Octopus.Platform.Tests;

public class OwnedProcessTests
{
    [Fact]
    public async Task Terminate_kills_descendants_even_after_the_group_leader_has_exited()
    {
        if (OperatingSystem.IsWindows()) return;

        var psi = new ProcessStartInfo
        {
            FileName = "/bin/sh",
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        psi.ArgumentList.Add("-c");
        psi.ArgumentList.Add("sleep 30 & echo $!; exit 0");

        using var process = OwnedProcess.Start(psi);
        using var stdout = new StreamReader(process.StandardOutput, Encoding.UTF8, leaveOpen: true);

        var pidLine = await stdout.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(int.TryParse(pidLine, out var descendantPid), $"Expected descendant pid, got '{pidLine}'.");
        await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));

        Assert.True(IsUnixProcessAlive(descendantPid), $"Descendant {descendantPid} should survive its leader before cleanup.");

        await process.TerminateGroupAsync(TimeSpan.FromMilliseconds(300));
        await process.TerminateGroupAsync(TimeSpan.FromMilliseconds(300));

        Assert.True(await WaitForUnixProcessExitAsync(descendantPid, TimeSpan.FromSeconds(2)),
            $"Descendant {descendantPid} survived owned process-group cleanup.");

        process.Dispose();
        process.Dispose();
    }

    [Fact]
    public void Parent_pipe_handles_are_close_on_exec()
    {
        if (OperatingSystem.IsWindows()) return;

        using var process = OwnedProcess.Start(Redirected("/bin/cat"));
        AssertCloseOnExec(process.StandardInput);
        AssertCloseOnExec(process.StandardOutput);
        AssertCloseOnExec(process.StandardError);
    }

    [Fact]
    public void Mac_arm64_pipe_fallback_sets_close_on_exec_without_pipe2()
    {
        if (!OperatingSystem.IsMacOS() || RuntimeInformation.ProcessArchitecture != Architecture.Arm64) return;

        var lowFds = new List<UnixFd>();
        UnixFd? read = null;
        UnixFd? write = null;
        try
        {
            UnixCloseOnExecPipe.CreatePipePair(usePipe2: false, lowFds, out read, out write);
            Assert.True(read.Fd > 2);
            Assert.True(write.Fd > 2);
            AssertCloseOnExec(read.Fd);
            AssertCloseOnExec(write.Fd);
        }
        finally
        {
            read?.Dispose();
            write?.Dispose();
            foreach (var lowFd in lowFds)
            {
                lowFd.Dispose();
            }
        }
    }

    [Fact]
    public void Pipe_handles_remain_close_on_exec_when_low_standard_descriptors_are_free()
    {
        if (OperatingSystem.IsWindows()) return;

        var probeLowFds = new List<UnixFd>(3);
        var lowFds = new List<UnixFd>(4);
        UnixFd? probeRead = null;
        UnixFd? probeWrite = null;
        UnixFd? read = null;
        UnixFd? write = null;
        try
        {
            UnixCloseOnExecPipe.CreatePipePair(usePipe2: !OperatingSystem.IsMacOS(), probeLowFds, out probeRead, out probeWrite);
            var minimumAllowedFd = Math.Max(probeRead.Fd, probeWrite.Fd) + 2;

            UnixCloseOnExecPipe.CreatePipePair(
                usePipe2: !OperatingSystem.IsMacOS(),
                lowFds,
                out read,
                out write,
                minimumAllowedFd);

            Assert.True(read.Fd >= minimumAllowedFd, $"Expected read fd >= {minimumAllowedFd}, got {read.Fd}.");
            Assert.True(write.Fd >= minimumAllowedFd, $"Expected write fd >= {minimumAllowedFd}, got {write.Fd}.");
            Assert.All(lowFds, retained => Assert.True(retained.Fd < minimumAllowedFd));
            AssertCloseOnExec(read.Fd);
            AssertCloseOnExec(write.Fd);
        }
        finally
        {
            read?.Dispose();
            write?.Dispose();
            probeRead?.Dispose();
            probeWrite?.Dispose();
            foreach (var lowFd in lowFds)
            {
                lowFd.Dispose();
            }
            foreach (var lowFd in probeLowFds)
            {
                lowFd.Dispose();
            }
        }
    }

    [Fact]
    public async Task Later_owned_process_does_not_keep_earlier_child_stdin_pipe_open()
    {
        if (OperatingSystem.IsWindows()) return;

        var first = OwnedProcess.Start(Redirected("/bin/cat"));
        try
        {
            var secondPsi = Redirected("/bin/sh");
            secondPsi.ArgumentList.Add("-c");
            secondPsi.ArgumentList.Add("sleep 5");
            using var second = OwnedProcess.Start(secondPsi);

            first.CloseStandardInput();
            await first.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(2));
        }
        finally
        {
            first.Dispose();
        }
    }

    [Fact]
    public async Task Dispose_after_leader_exit_still_kills_descendants()
    {
        if (OperatingSystem.IsWindows()) return;

        var psi = Redirected("/bin/sh");
        psi.ArgumentList.Add("-c");
        psi.ArgumentList.Add("sleep 30 & echo $!; exit 0");

        var process = OwnedProcess.Start(psi);
        var descendantPid = -1;
        try
        {
            using var stdout = new StreamReader(process.StandardOutput, Encoding.UTF8, leaveOpen: true);
            var pidLine = await stdout.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(5));
            Assert.True(int.TryParse(pidLine, out descendantPid), $"Expected descendant pid, got '{pidLine}'.");
            await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));

            process.Dispose();

            Assert.True(await WaitForUnixProcessExitAsync(descendantPid, TimeSpan.FromSeconds(2)),
                $"Descendant {descendantPid} survived Dispose after leader exit.");
        }
        finally
        {
            if (descendantPid > 0 && IsUnixProcessAlive(descendantPid))
            {
                _ = UnixKill(descendantPid, 9);
            }
            process.Dispose();
        }
    }

    [Fact]
    public async Task Sigpipe_is_reset_to_default_in_spawned_children()
    {
        if (OperatingSystem.IsWindows()) return;

        using var process = OwnedProcess.Start(Redirected("/bin/cat"));
        process.StandardOutput.Dispose();
        process.StandardInput.WriteByte((byte)'x');
        process.CloseStandardInput();

        await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(13, process.ExitSignal);
        Assert.Equal(141, process.ExitCode);
    }

    [Fact]
    public async Task Sigpipe_is_unblocked_and_reset_even_when_caller_thread_blocks_it()
    {
        if (OperatingSystem.IsWindows()) return;

        OwnedProcess? started = null;
        var blockedSet = Marshal.AllocHGlobal(128);
        var previousSet = Marshal.AllocHGlobal(128);
        try
        {
            Assert.Equal(0, UnixSigEmptySet(blockedSet));
            Assert.Equal(0, UnixSigAddSet(blockedSet, 13));
            var sigBlock = OperatingSystem.IsMacOS() ? 1 : 0;
            var sigSetMask = OperatingSystem.IsMacOS() ? 3 : 2;
            var thread = new Thread(() =>
            {
                Assert.Equal(0, UnixPthreadSigMask(sigBlock, blockedSet, previousSet));
                try
                {
                    started = OwnedProcess.Start(Redirected("/bin/cat"));
                }
                finally
                {
                    _ = UnixPthreadSigMask(sigSetMask, previousSet, IntPtr.Zero);
                }
            });
            thread.Start();
            thread.Join();

            using var process = started!;
            process.StandardOutput.Dispose();
            process.StandardInput.WriteByte((byte)'x');
            process.CloseStandardInput();

            await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
            Assert.Equal(13, process.ExitSignal);
            Assert.Equal(141, process.ExitCode);
        }
        finally
        {
            Marshal.FreeHGlobal(blockedSet);
            Marshal.FreeHGlobal(previousSet);
        }
    }

    [Fact]
    public async Task Exited_leader_without_descendants_is_reaped_before_exit_completion()
    {
        if (OperatingSystem.IsWindows()) return;

        var psi = Redirected("/bin/sh");
        psi.ArgumentList.Add("-c");
        psi.ArgumentList.Add("exit 0");
        using var process = OwnedProcess.Start(psi);

        await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(IsUnixProcessPresent(process.Id),
            $"Leader {process.Id} should be reaped immediately when no descendant keeps its process group alive.");
    }

    [Fact]
    public async Task Exited_leader_zombie_pins_process_group_while_a_descendant_survives()
    {
        if (OperatingSystem.IsWindows()) return;

        var psi = Redirected("/bin/sh");
        psi.ArgumentList.Add("-c");
        psi.ArgumentList.Add("sleep 30 & echo $!; exit 0");

        using var process = OwnedProcess.Start(psi);
        var descendantPid = -1;
        try
        {
            using var stdout = new StreamReader(process.StandardOutput, Encoding.UTF8, leaveOpen: true);
            var pidLine = await stdout.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(5));
            Assert.True(int.TryParse(pidLine, out descendantPid), $"Expected descendant pid, got '{pidLine}'.");
            await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));

            Assert.True(IsUnixProcessPresent(process.Id),
                $"Leader {process.Id} should remain as a zombie pinning its process group while descendant {descendantPid} survives.");

            await process.TerminateGroupAsync(TimeSpan.FromMilliseconds(300));
            Assert.True(await WaitForUnixProcessAbsentAsync(process.Id, TimeSpan.FromSeconds(2)),
                $"Leader {process.Id} remained present after process-group cleanup.");
            Assert.True(await WaitForUnixProcessExitAsync(descendantPid, TimeSpan.FromSeconds(2)),
                $"Descendant {descendantPid} survived process-group cleanup.");
        }
        finally
        {
            if (descendantPid > 0 && IsUnixProcessAlive(descendantPid))
            {
                _ = UnixKill(descendantPid, 9);
            }
        }
    }

    [Fact]
    public async Task Windows_owned_process_writes_stdout_and_reports_exit_code()
    {
        if (!OperatingSystem.IsWindows()) return;

        var psi = Redirected("cmd.exe");
        psi.ArgumentList.Add("/c");
        psi.ArgumentList.Add("echo windows-owned-ok");
        using var process = OwnedProcess.Start(psi);
        using var stdout = new StreamReader(process.StandardOutput, Encoding.UTF8, leaveOpen: true);

        Assert.Equal("windows-owned-ok", await stdout.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(5)));
        await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(0, process.ExitCode);
    }

    [Fact]
    public async Task Windows_terminate_group_kills_background_descendant_tree_after_leader_exit()
    {
        if (!OperatingSystem.IsWindows()) return;

        var root = Directory.CreateTempSubdirectory("octopus-owned-windows-tree-").FullName;
        var childScript = Path.Combine(root, "child.ps1");
        var launcher = Path.Combine(root, "launcher.cmd");
        File.WriteAllText(childScript,
            "$p = Start-Process -PassThru -NoNewWindow powershell -ArgumentList '-NoProfile','-Command','Start-Sleep -Seconds 30'\r\n" +
            "Write-Output ('PID=' + $p.Id)\r\n" +
            "Start-Sleep -Seconds 30\r\n",
            new UTF8Encoding(false));
        File.WriteAllText(launcher,
            "@echo off\r\nstart /b powershell -NoProfile -ExecutionPolicy Bypass -File \"" + childScript + "\"\r\n",
            new UTF8Encoding(false));

        var psi = Redirected("cmd.exe");
        psi.ArgumentList.Add("/c");
        psi.ArgumentList.Add(launcher);
        using var process = OwnedProcess.Start(psi);
        var descendantPid = -1;
        try
        {
            using var stdout = new StreamReader(process.StandardOutput, Encoding.UTF8, leaveOpen: true);
            string? pidLine = null;
            using var readCts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            while (await stdout.ReadLineAsync(readCts.Token) is { } line)
            {
                if (line.StartsWith("PID=", StringComparison.Ordinal))
                {
                    pidLine = line["PID=".Length..].Trim();
                    break;
                }
            }
            Assert.True(int.TryParse(pidLine, out descendantPid), $"Expected descendant pid, got '{pidLine}'.");
            await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
            Assert.True(IsWindowsProcessAlive(descendantPid), $"Descendant {descendantPid} should survive its leader before cleanup.");

            await process.TerminateGroupAsync(TimeSpan.FromMilliseconds(300));
            Assert.True(await WaitForWindowsProcessExitAsync(descendantPid, TimeSpan.FromSeconds(3)),
                $"Descendant {descendantPid} survived Windows Job Object cleanup.");
        }
        finally
        {
            if (descendantPid > 0 && IsWindowsProcessAlive(descendantPid))
            {
                try { Process.GetProcessById(descendantPid).Kill(entireProcessTree: true); } catch { }
            }
            try { Directory.Delete(root, recursive: true); } catch (IOException) { }
        }
    }

    [Fact]
    public void Windows_empty_environment_block_is_double_nul()
    {
        var backendType = typeof(OwnedProcess).GetNestedType("WindowsOwnedProcessBackend", System.Reflection.BindingFlags.NonPublic);
        var method = backendType?.GetMethod("BuildEnvironmentBlock", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static);
        Assert.NotNull(backendType);
        Assert.NotNull(method);

        var psi = new ProcessStartInfo { FileName = "cmd.exe" };
        psi.Environment.Clear();
        var block = Assert.IsType<string>(method.Invoke(null, [psi]));
        Assert.Equal("\0\0", block);
    }

    [Fact]
    public void Windows_startup_info_ex_layout_matches_win64_abi()
    {
        if (IntPtr.Size != 8) return;
        var backendType = typeof(OwnedProcess).GetNestedType("WindowsOwnedProcessBackend", System.Reflection.BindingFlags.NonPublic);
        var startupType = backendType?.GetNestedType("StartupInfo", System.Reflection.BindingFlags.NonPublic);
        var startupExType = backendType?.GetNestedType("StartupInfoEx", System.Reflection.BindingFlags.NonPublic);
        Assert.NotNull(startupType);
        Assert.NotNull(startupExType);

        Assert.Equal(104, Marshal.SizeOf(startupType));
        Assert.Equal(112, Marshal.SizeOf(startupExType));
    }

    [Fact]
    public async Task WaitForExit_reports_exit_codes_and_signals()
    {
        if (OperatingSystem.IsWindows()) return;

        var exitPsi = Redirected("/bin/sh");
        exitPsi.ArgumentList.Add("-c");
        exitPsi.ArgumentList.Add("exit 42");
        using (var exited = OwnedProcess.Start(exitPsi))
        {
            await exited.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(42, exited.ExitCode);
            Assert.Null(exited.ExitSignal);
        }

        var signalPsi = Redirected("/bin/sh");
        signalPsi.ArgumentList.Add("-c");
        signalPsi.ArgumentList.Add("sleep 30");
        using (var signaled = OwnedProcess.Start(signalPsi))
        {
            Assert.Equal(0, UnixKill(signaled.Id, 15));
            await signaled.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(15, signaled.ExitSignal);
            Assert.Equal(143, signaled.ExitCode);
            await signaled.TerminateGroupAsync(TimeSpan.FromMilliseconds(100));
        }
    }

    [Fact]
    public void Start_rejects_process_startinfo_arguments_string()
    {
        var psi = Redirected("/bin/cat");
        psi.Arguments = "-n";

        var ex = Assert.Throws<ArgumentException>(() =>
        {
            using var process = OwnedProcess.Start(psi);
        });
        Assert.Contains("OwnedProcess requires ProcessStartInfo.ArgumentList", ex.Message);
    }

    [Fact]
    public async Task Relative_executable_paths_resolve_against_the_child_working_directory()
    {
        if (OperatingSystem.IsWindows()) return;

        var root = Directory.CreateTempSubdirectory("octopus-owned-relative-").FullName;
        try
        {
            WriteExecutable(root, "tool", "#!/bin/sh\nprintf 'relative-ok\\n'\n");
            var psi = Redirected("./tool");
            psi.WorkingDirectory = root;
            using var process = OwnedProcess.Start(psi);
            using var stdout = new StreamReader(process.StandardOutput, Encoding.UTF8, leaveOpen: true);
            Assert.Equal("relative-ok", await stdout.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(5)));
            await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch (IOException) { }
        }
    }

    [Fact]
    public async Task Empty_path_entries_are_treated_as_the_child_working_directory()
    {
        if (OperatingSystem.IsWindows()) return;

        var root = Directory.CreateTempSubdirectory("octopus-owned-empty-path-").FullName;
        try
        {
            WriteExecutable(root, "tool", "#!/bin/sh\nprintf 'empty-path-ok\\n'\n");
            var psi = Redirected("tool");
            psi.WorkingDirectory = root;
            psi.Environment.Clear();
            psi.Environment["PATH"] = ":";
            using var process = OwnedProcess.Start(psi);
            using var stdout = new StreamReader(process.StandardOutput, Encoding.UTF8, leaveOpen: true);
            Assert.Equal("empty-path-ok", await stdout.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(5)));
            await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch (IOException) { }
        }
    }

    private static ProcessStartInfo Redirected(string fileName) => new()
    {
        FileName = fileName,
        RedirectStandardInput = true,
        RedirectStandardOutput = true,
        RedirectStandardError = true,
        UseShellExecute = false,
    };

    private static void WriteExecutable(string directory, string name, string contents)
    {
        var path = Path.Combine(directory, name);
        File.WriteAllText(path, contents, new UTF8Encoding(false));
        File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    }

    private static void AssertCloseOnExec(Stream stream)
    {
        var fileStream = Assert.IsType<FileStream>(stream);
        AssertCloseOnExec((int)fileStream.SafeFileHandle.DangerousGetHandle());
    }

    private static void AssertCloseOnExec(int fd)
    {
        var flags = UnixFcntlGetFd(fd, 1);
        Assert.True(flags >= 0, $"fcntl(F_GETFD) failed for fd {fd} with errno {Marshal.GetLastPInvokeError()}.");
        Assert.NotEqual(0, flags & 1);
    }

    private static bool IsUnixProcessAlive(int pid)
    {
        if (OperatingSystem.IsLinux() && IsLinuxZombie(pid)) return false;
        if (UnixKill(pid, 0) == 0) return true;
        return Marshal.GetLastPInvokeError() != 3;
    }

    private static bool IsUnixProcessPresent(int pid)
    {
        if (UnixKill(pid, 0) == 0) return true;
        return Marshal.GetLastPInvokeError() == 1;
    }

    private static bool IsWindowsProcessAlive(int pid)
    {
        try
        {
            using var process = Process.GetProcessById(pid);
            return !process.HasExited;
        }
        catch (ArgumentException)
        {
            return false;
        }
        catch (InvalidOperationException)
        {
            return false;
        }
    }

    private static async Task<bool> WaitForWindowsProcessExitAsync(int pid, TimeSpan timeout)
    {
        using var cts = new CancellationTokenSource(timeout);
        while (!cts.IsCancellationRequested)
        {
            if (!IsWindowsProcessAlive(pid)) return true;
            try { await Task.Delay(25, cts.Token); } catch (OperationCanceledException) { break; }
        }
        return !IsWindowsProcessAlive(pid);
    }

    private static bool IsLinuxZombie(int pid)
    {
        try
        {
            var stat = File.ReadAllText($"/proc/{pid}/stat");
            var closeParen = stat.LastIndexOf(')');
            return closeParen >= 0 && closeParen + 2 < stat.Length && stat[closeParen + 2] == 'Z';
        }
        catch
        {
            return false;
        }
    }

    private static async Task<bool> WaitForUnixProcessExitAsync(int pid, TimeSpan timeout)
    {
        using var cts = new CancellationTokenSource(timeout);
        while (!cts.IsCancellationRequested)
        {
            if (!IsUnixProcessAlive(pid)) return true;
            try { await Task.Delay(25, cts.Token); } catch (OperationCanceledException) { break; }
        }
        return !IsUnixProcessAlive(pid);
    }

    private static async Task<bool> WaitForUnixProcessAbsentAsync(int pid, TimeSpan timeout)
    {
        using var cts = new CancellationTokenSource(timeout);
        while (!cts.IsCancellationRequested)
        {
            if (!IsUnixProcessPresent(pid)) return true;
            try { await Task.Delay(25, cts.Token); } catch (OperationCanceledException) { break; }
        }
        return !IsUnixProcessPresent(pid);
    }

    [DllImport("libc", EntryPoint = "kill", SetLastError = true)]
    private static extern int UnixKill(int pid, int sig);

    [DllImport("libc", EntryPoint = "fcntl", SetLastError = true)]
    private static extern int UnixFcntlGetFd(int fd, int command);

    [DllImport("libc", EntryPoint = "sigemptyset", SetLastError = true)]
    private static extern int UnixSigEmptySet(IntPtr set);

    [DllImport("libc", EntryPoint = "sigaddset", SetLastError = true)]
    private static extern int UnixSigAddSet(IntPtr set, int sig);

    [DllImport("libc", EntryPoint = "pthread_sigmask")]
    private static extern int UnixPthreadSigMask(int how, IntPtr set, IntPtr oldSet);
}
