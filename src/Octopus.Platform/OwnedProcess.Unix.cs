using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;
using Octopus.Platform.Unix;

namespace Octopus.Platform;

public sealed partial class OwnedProcess
{
    private sealed partial class UnixOwnedProcessBackend : IOwnedProcessBackend
    {
        private const int PosixSpawnSetProcessGroup = 0x0002;
        private const int PosixSpawnSetSigDefault = 0x0004;
        private const int PosixSpawnSetSigMask = 0x0008;
        private const int PosixSpawnCloexecDefault = 0x4000;
        private const int EIntr = 4;
        private const int EPERM = 1;
        private const int ESrch = 3;
        private const int EChild = 10;
        private const int SigTerm = 15;
        private const int SigKill = 9;
        private const int SigPipe = 13;
        private const int PidTypeProcess = 1;
        private const int WExited = 4;
        private const int CldExited = 1;
        private const int CldKilled = 2;
        private const int CldDumped = 3;

        private static readonly object NativeProbeGate = new();
        private static IntPtr s_libcHandle;
        private static bool s_nativeProbeCompleted;
        private static bool s_nativeSupportAvailable;
        private static bool s_hasChdir;
        private static bool s_useStandardChdir;
        private static bool s_usePipe2;

        private readonly object _exitGate = new();
        private readonly object _pgidGate = new();
        private readonly SemaphoreSlim _groupCleanupGate = new(1, 1);
        private readonly TaskCompletionSource _exitedCompletion = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly Stream _standardInput;
        private readonly Stream _standardOutput;
        private readonly Stream _standardError;
        private int _exited;
        private int? _exitCode;
        private int? _exitSignal;
        private int _groupTerminated;
        private int _leaderReaped;
        private int _stdinClosed;
        private int _disposed;

        private UnixOwnedProcessBackend(
            int pid,
            Stream standardInput,
            Stream standardOutput,
            Stream standardError)
        {
            Id = pid;
            _standardInput = standardInput;
            _standardOutput = standardOutput;
            _standardError = standardError;
        }

        public static IOwnedProcessBackend? TryStart(ProcessStartInfo startInfo)
        {
            if (!OperatingSystem.IsMacOS() && !OperatingSystem.IsLinux()) return null;
            var needsChdir = !string.IsNullOrWhiteSpace(startInfo.WorkingDirectory);
            if (!TryGetSpawnSupport(needsChdir, out var useStandardChdir)) return null;
            return StartCore(startInfo, useStandardChdir);
        }

        public event Action? Exited;
        public int Id { get; }
        public Stream StandardInput => _standardInput;
        public Stream StandardOutput => _standardOutput;
        public Stream StandardError => _standardError;
        public bool HasExited => Volatile.Read(ref _exited) != 0;
        public int? ExitCode => HasExited ? _exitCode : null;
        public int? ExitSignal => HasExited ? _exitSignal : null;

        public Task WaitForExitAsync(CancellationToken cancellationToken) =>
            _exitedCompletion.Task.WaitAsync(cancellationToken);

        public async Task TerminateGroupAsync(TimeSpan gracePeriod, CancellationToken cancellationToken)
        {
            var processGroupId = Id;
            if (!IsSafeUnixProcessGroup(processGroupId))
            {
                SignalOwnedProcess(SigKill);
                await WaitForExitBoundedAsync(cancellationToken).ConfigureAwait(false);
                ReapLeaderAfterExit();
                return;
            }
            if (Volatile.Read(ref _groupTerminated) != 0) return;

            await _groupCleanupGate.WaitAsync(CancellationToken.None).ConfigureAwait(false);
            try
            {
                if (Volatile.Read(ref _groupTerminated) != 0) return;

                SignalOwnedProcessGroup(SigTerm);
                var boundedGraceMs = Math.Clamp(gracePeriod.TotalMilliseconds, 0, int.MaxValue - 1);
                var deadline = Stopwatch.GetTimestamp() + (long)(boundedGraceMs * Stopwatch.Frequency / 1000.0);
                var completed = false;
                while (true)
                {
                    if (HasExited && !IsUnixProcessGroupAlive(processGroupId))
                    {
                        completed = true;
                        break;
                    }
                    if (Stopwatch.GetTimestamp() >= deadline || cancellationToken.IsCancellationRequested) break;
                    try { await Task.Delay(20, cancellationToken).ConfigureAwait(false); }
                    catch (OperationCanceledException) { break; }
                }

                if (!completed)
                {
                    if (!HasExited || IsUnixProcessGroupAlive(processGroupId))
                    {
                        SignalOwnedProcessGroup(SigKill);
                        var killDeadline = Stopwatch.GetTimestamp() + Stopwatch.Frequency / 2;
                        while (Stopwatch.GetTimestamp() < killDeadline)
                        {
                            if (HasExited && !IsUnixProcessGroupAlive(processGroupId))
                            {
                                completed = true;
                                break;
                            }
                            await Task.Delay(15, CancellationToken.None).ConfigureAwait(false);
                        }
                    }
                    else
                    {
                        completed = true;
                    }
                }

                if (!completed
                    && ((HasExited && !IsUnixProcessGroupAlive(processGroupId)) || Volatile.Read(ref _leaderReaped) != 0))
                {
                    completed = true;
                }

                if (completed)
                {
                    Volatile.Write(ref _groupTerminated, 1);
                    ReapLeaderAfterExit();
                }
            }
            finally
            {
                _groupCleanupGate.Release();
            }
        }

        public void CloseStandardInput()
        {
            if (Interlocked.Exchange(ref _stdinClosed, 1) != 0) return;
            try { _standardInput.Dispose(); } catch { }
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            try { TerminateGroupAsync(TimeSpan.FromMilliseconds(150), CancellationToken.None).GetAwaiter().GetResult(); } catch { }
            CloseStandardInput();
            try { _standardOutput.Dispose(); } catch { }
            try { _standardError.Dispose(); } catch { }
            ReapLeaderAfterExit();
        }

        private async Task WaitForExitBoundedAsync(CancellationToken cancellationToken)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromMilliseconds(500));
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token, cancellationToken);
            try { await WaitForExitAsync(linked.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) { }
        }

        private static UnixOwnedProcessBackend StartCore(ProcessStartInfo startInfo, bool useStandardChdir)
        {
            var executable = ResolveExecutable(startInfo);
            var environment = BuildEnvironment(startInfo);
            var argvValues = new string[startInfo.ArgumentList.Count + 1];
            argvValues[0] = startInfo.FileName;
            for (var i = 0; i < startInfo.ArgumentList.Count; i++)
            {
                argvValues[i + 1] = startInfo.ArgumentList[i];
            }

            UnixFd? stdinRead = null;
            UnixFd? stdinWrite = null;
            UnixFd? stdoutRead = null;
            UnixFd? stdoutWrite = null;
            UnixFd? stderrRead = null;
            UnixFd? stderrWrite = null;
            Stream? stdin = null;
            Stream? stdout = null;
            Stream? stderr = null;
            var pid = -1;
            var lowFds = new List<UnixFd>(3);

            try
            {
                UnixCloseOnExecPipe.CreatePipePair(s_usePipe2, lowFds, out stdinRead, out stdinWrite);
                UnixCloseOnExecPipe.CreatePipePair(s_usePipe2, lowFds, out stdoutRead, out stdoutWrite);
                UnixCloseOnExecPipe.CreatePipePair(s_usePipe2, lowFds, out stderrRead, out stderrWrite);

                using var attributes = PosixSpawnAttributes.Create();
                using var actions = PosixSpawnFileActions.Create();
                using var executablePath = NativeUtf8String.Create(executable);
                using var workingDirectory = NativeUtf8String.Create(startInfo.WorkingDirectory);
                using var argv = NativeStringArray.Create(argvValues);
                using var envp = NativeStringArray.Create(environment);
                using var defaultSignals = NativeSignalSet.CreateWithSingleSignal(SigPipe);
                using var emptySignalMask = NativeSignalSet.CreateEmpty();

                if (!string.IsNullOrWhiteSpace(startInfo.WorkingDirectory))
                {
                    CheckSpawnResult(AddChdir(actions.Pointer, workingDirectory.Pointer, useStandardChdir), "add chdir");
                }

                CheckSpawnResult(PosixSpawnFileActionsAddDup2(actions.Pointer, stdinRead.Fd, 0), "dup stdin");
                CheckSpawnResult(PosixSpawnFileActionsAddDup2(actions.Pointer, stdoutWrite.Fd, 1), "dup stdout");
                CheckSpawnResult(PosixSpawnFileActionsAddDup2(actions.Pointer, stderrWrite.Fd, 2), "dup stderr");
                foreach (var fd in new[] { stdinRead, stdoutWrite, stderrWrite, stdinWrite, stdoutRead, stderrRead })
                {
                    CheckSpawnResult(PosixSpawnFileActionsAddClose(actions.Pointer, fd.Fd), "close pipe");
                }

                CheckSpawnResult(PosixSpawnAttrSetProcessGroup(attributes.Pointer, 0), "set process group");
                CheckSpawnResult(PosixSpawnAttrSetSigDefault(attributes.Pointer, defaultSignals.Pointer), "set default signals");
                CheckSpawnResult(PosixSpawnAttrSetSigMask(attributes.Pointer, emptySignalMask.Pointer), "set signal mask");
                var spawnFlags = PosixSpawnSetProcessGroup | PosixSpawnSetSigDefault | PosixSpawnSetSigMask;
                if (OperatingSystem.IsMacOS())
                {
                    spawnFlags |= PosixSpawnCloexecDefault;
                }
                CheckSpawnResult(PosixSpawnAttrSetFlags(attributes.Pointer, (short)spawnFlags), "set spawn flags");

                var spawnResult = PosixSpawn(ref pid, executablePath.Pointer, actions.Pointer, attributes.Pointer, argv.Pointer, envp.Pointer);
                if (spawnResult != 0)
                {
                    throw new System.ComponentModel.Win32Exception(spawnResult, $"posix_spawn failed for '{executable}'.");
                }
                stdinRead.Dispose();
                stdoutWrite.Dispose();
                stderrWrite.Dispose();

                try
                {
                    stdin = CreatePipeStream(stdinWrite, FileAccess.Write);
                    stdout = CreatePipeStream(stdoutRead, FileAccess.Read);
                    stderr = CreatePipeStream(stderrRead, FileAccess.Read);
                    var backend = new UnixOwnedProcessBackend(pid, stdin, stdout, stderr);
                    backend.StartWaiter();
                    return backend;
                }
                catch
                {
                    try { stdin?.Dispose(); } catch { }
                    try { stdout?.Dispose(); } catch { }
                    try { stderr?.Dispose(); } catch { }
                    KillAndReapAbandonedChild(pid);
                    throw;
                }
            }
            finally
            {
                foreach (var lowFd in lowFds)
                {
                    lowFd.Dispose();
                }
                stdinRead?.Dispose();
                stdinWrite?.Dispose();
                stdoutRead?.Dispose();
                stdoutWrite?.Dispose();
                stderrRead?.Dispose();
                stderrWrite?.Dispose();
            }
        }

        private void StartWaiter()
        {
            var waiter = new Thread(WaitForLeaderExit)
            {
                IsBackground = true,
                Name = $"OwnedProcessWaiter-{Id}",
            };
            waiter.Start();
        }

        private void WaitForLeaderExit()
        {
            var info = AllocateZeroed(256);
            try
            {
                int? exitCode = null;
                int? exitSignal = null;
                var observed = false;
                while (true)
                {
                    unsafe
                    {
                        NativeMemory.Clear((void*)info, 256);
                    }
                    var result = UnixWaitId(PidTypeProcess, Id, info, WExited | WaitNoWait);
                    if (result == 0)
                    {
                        var childPid = Marshal.ReadInt32(info, SigInfoPidOffset);
                        if (childPid == Id)
                        {
                            var childCode = Marshal.ReadInt32(info, 8);
                            var childStatus = Marshal.ReadInt32(info, SigInfoStatusOffset);
                            if (childCode == CldExited)
                            {
                                exitCode = childStatus;
                            }
                            else if (childCode is CldKilled or CldDumped)
                            {
                                exitSignal = childStatus;
                                exitCode = 128 + childStatus;
                            }
                            observed = true;
                        }
                        break;
                    }
                    if (result < 0)
                    {
                        var error = Marshal.GetLastPInvokeError();
                        if (error == EIntr) continue;
                        if (error == EChild)
                        {
                            lock (_pgidGate)
                            {
                                Volatile.Write(ref _leaderReaped, 1);
                            }
                        }
                    }
                    break;
                }
                CompleteExit(observed, exitCode, exitSignal);
            }
            finally
            {
                Free(info);
            }
        }

        private void CompleteExit(bool observed, int? exitCode, int? exitSignal)
        {
            if (!observed)
            {
                exitCode = null;
                exitSignal = null;
            }

            lock (_exitGate)
            {
                if (Volatile.Read(ref _exited) != 0) return;
                _exitCode = exitCode;
                _exitSignal = exitSignal;
                Volatile.Write(ref _exited, 1);
            }
            if (IsSafeUnixProcessGroup(Id) && !IsUnixProcessGroupAlive(Id))
            {
                Volatile.Write(ref _groupTerminated, 1);
                ReapLeaderAfterExit();
            }
            _exitedCompletion.TrySetResult();
            try { Exited?.Invoke(); }
            catch { }
        }

        private void ReapLeaderAfterExit()
        {
            if (!HasExited || Volatile.Read(ref _leaderReaped) != 0) return;
            lock (_pgidGate)
            {
                if (Volatile.Read(ref _leaderReaped) != 0 || !HasExited) return;
                while (true)
                {
                    var result = UnixWaitPid(Id, out _, 0);
                    if (result == Id)
                    {
                        Volatile.Write(ref _leaderReaped, 1);
                        return;
                    }
                    if (result < 0)
                    {
                        var error = Marshal.GetLastPInvokeError();
                        if (error == EIntr) continue;
                        if (error == EChild)
                        {
                            Volatile.Write(ref _leaderReaped, 1);
                        }
                    }
                    return;
                }
            }
        }

        private static void KillAndReapAbandonedChild(int pid)
        {
            if (pid <= 1) return;
            SignalUnixProcessGroup(pid, SigKill);
            SignalProcess(pid, SigKill);
            while (true)
            {
                var result = UnixWaitPid(pid, out _, 0);
                if (result == pid) return;
                if (result < 0)
                {
                    var error = Marshal.GetLastPInvokeError();
                    if (error == EIntr) continue;
                }
                return;
            }
        }

        private static bool TryGetSpawnSupport(bool needsChdir, out bool useStandardChdir)
        {
            ProbeNativeSupportOnce();
            useStandardChdir = s_useStandardChdir;
            if (!s_nativeSupportAvailable) return false;
            return !needsChdir || s_hasChdir;
        }

        private static void ProbeNativeSupportOnce()
        {
            lock (NativeProbeGate)
            {
                if (s_nativeProbeCompleted) return;
                s_nativeProbeCompleted = true;
                if (!TryLoadLibc(out s_libcHandle)) return;
                string[] required =
                [
                    "posix_spawn",
                    "posix_spawnattr_init",
                    "posix_spawnattr_destroy",
                    "posix_spawnattr_setpgroup",
                    "posix_spawnattr_setflags",
                    "posix_spawnattr_setsigdefault",
                    "posix_spawnattr_setsigmask",
                    "sigemptyset",
                    "sigaddset",
                    "posix_spawn_file_actions_init",
                    "posix_spawn_file_actions_destroy",
                    "posix_spawn_file_actions_adddup2",
                    "posix_spawn_file_actions_addclose",
                    "pipe",
                    "fcntl",
                    "close",
                    "waitpid",
                    "waitid",
                    "kill",
                    "getpgrp",
                ];
                foreach (var name in required)
                {
                    if (!NativeLibrary.TryGetExport(s_libcHandle, name, out _)) return;
                }
                s_usePipe2 = NativeLibrary.TryGetExport(s_libcHandle, "pipe2", out _);
                if (!s_usePipe2 && OperatingSystem.IsLinux()) return;
                s_useStandardChdir = NativeLibrary.TryGetExport(s_libcHandle, "posix_spawn_file_actions_addchdir", out _);
                s_hasChdir = s_useStandardChdir || NativeLibrary.TryGetExport(s_libcHandle, "posix_spawn_file_actions_addchdir_np", out _);
                s_nativeSupportAvailable = true;
            }
        }

        private static bool TryLoadLibc(out IntPtr libc)
        {
            var candidates = OperatingSystem.IsMacOS()
                ? new[] { "libc", "libSystem.B.dylib", "/usr/lib/libSystem.B.dylib" }
                : new[] { "libc", "libc.so.6" };
            foreach (var candidate in candidates)
            {
                if (NativeLibrary.TryLoad(candidate, out libc)) return true;
            }
            libc = IntPtr.Zero;
            return false;
        }

        private static int AddChdir(IntPtr actions, IntPtr path, bool useStandardChdir) =>
            useStandardChdir
                ? PosixSpawnFileActionsAddChdir(actions, path)
                : PosixSpawnFileActionsAddChdirNp(actions, path);

        private static string ResolveExecutable(ProcessStartInfo startInfo)
        {
            var fileName = startInfo.FileName;
            if (string.IsNullOrWhiteSpace(fileName))
            {
                throw new ArgumentException("A process file name is required.", nameof(startInfo));
            }
            var childBaseDirectory = !string.IsNullOrWhiteSpace(startInfo.WorkingDirectory)
                ? Path.GetFullPath(startInfo.WorkingDirectory)
                : Environment.CurrentDirectory;
            if (fileName.Contains('/', StringComparison.Ordinal))
            {
                return Path.IsPathRooted(fileName)
                    ? Path.GetFullPath(fileName)
                    : Path.GetFullPath(fileName, childBaseDirectory);
            }

            string? searchPath = null;
            if (startInfo.Environment.TryGetValue("PATH", out var configuredPath))
            {
                searchPath = configuredPath;
            }
            searchPath ??= Environment.GetEnvironmentVariable("PATH");
            foreach (var entry in (searchPath ?? "").Split(':'))
            {
                var directory = entry.Length == 0 ? childBaseDirectory : entry;
                string candidate;
                try
                {
                    candidate = Path.Combine(directory, fileName);
                    candidate = Path.IsPathRooted(candidate)
                        ? Path.GetFullPath(candidate)
                        : Path.GetFullPath(candidate, childBaseDirectory);
                }
                catch (ArgumentException) { continue; }
                if (UnixFile.IsExecutableFile(candidate)) return candidate;
            }
            throw new System.ComponentModel.Win32Exception(2, $"Executable '{fileName}' was not found on PATH.");
        }

        private static string[] BuildEnvironment(ProcessStartInfo startInfo)
        {
            var result = new List<string>(startInfo.Environment.Count);
            foreach (var (key, value) in startInfo.Environment)
            {
                if (value is null) continue;
                result.Add(key + "=" + value);
            }
            return [.. result];
        }

        private static Stream CreatePipeStream(UnixFd fd, FileAccess access)
        {
            var handle = new SafeFileHandle(fd.Fd, ownsHandle: true);
            try
            {
                var stream = new FileStream(handle, access, bufferSize: 4096, isAsync: true);
                fd.ReleaseOwnership();
                return stream;
            }
            catch
            {
                fd.ReleaseOwnership();
                handle.Dispose();
                throw;
            }
        }

        private static void CheckSpawnResult(int result, string operation)
        {
            if (result != 0)
            {
                throw new System.ComponentModel.Win32Exception(result, $"posix_spawn failed to {operation}.");
            }
        }

        private static bool IsSafeUnixProcessGroup(int processGroupId)
        {
            return processGroupId > 1
                && processGroupId != Environment.ProcessId
                && processGroupId != UnixGetProcessGroup();
        }

        private bool IsUnixProcessGroupAlive(int processGroupId)
        {
            if (!IsSafeUnixProcessGroup(processGroupId)) return false;
            lock (_pgidGate)
            {
                if (Volatile.Read(ref _leaderReaped) != 0) return false;
                if (UnixKill(-processGroupId, 0) == 0)
                {
                    if (OperatingSystem.IsLinux() && HasExited && TryLinuxProcessGroupHasLiveMember(processGroupId, out var liveMember))
                    {
                        return liveMember;
                    }
                    return true;
                }
                var error = Marshal.GetLastPInvokeError();
                if (error == ESrch) return false;
                if (OperatingSystem.IsMacOS() && error == EPERM && HasExited) return false;
                return true;
            }
        }

        private bool TryLinuxProcessGroupHasLiveMember(int processGroupId, out bool liveMember)
        {
            liveMember = false;
            if (!OperatingSystem.IsLinux()) return false;
            try
            {
                foreach (var directory in Directory.EnumerateDirectories("/proc"))
                {
                    var name = Path.GetFileName(directory);
                    if (!int.TryParse(name, out var pid) || pid == Id) continue;
                    string stat;
                    try { stat = File.ReadAllText(Path.Combine(directory, "stat")); }
                    catch { continue; }
                    var closeParen = stat.LastIndexOf(')');
                    if (closeParen < 0 || closeParen + 2 >= stat.Length) continue;
                    var fields = stat[(closeParen + 2)..].Split(' ', StringSplitOptions.RemoveEmptyEntries);
                    if (fields.Length < 3
                        || fields[0].Length == 0
                        || !int.TryParse(fields[2], out var processGroup))
                    {
                        continue;
                    }
                    if (processGroup == processGroupId && fields[0][0] != 'Z')
                    {
                        liveMember = true;
                        return true;
                    }
                }
                return true;
            }
            catch
            {
                return false;
            }
        }

        private void SignalOwnedProcessGroup(int signal)
        {
            if (!IsSafeUnixProcessGroup(Id)) return;
            lock (_pgidGate)
            {
                if (Volatile.Read(ref _leaderReaped) != 0) return;
                SignalUnixProcessGroup(Id, signal);
            }
        }

        private void SignalOwnedProcess(int signal)
        {
            lock (_pgidGate)
            {
                if (Volatile.Read(ref _leaderReaped) != 0) return;
                SignalProcess(Id, signal);
            }
        }

        private static void SignalUnixProcessGroup(int processGroupId, int signal)
        {
            if (!IsSafeUnixProcessGroup(processGroupId)) return;
            try { _ = UnixKill(-processGroupId, signal); }
            catch { }
        }

        private static void SignalProcess(int pid, int signal)
        {
            if (pid <= 1 || pid == Environment.ProcessId) return;
            try { _ = UnixKill(pid, signal); }
            catch { }
        }

        private static int WaitNoWait => OperatingSystem.IsMacOS() ? 0x20 : 0x01000000;

        private static int SigInfoPidOffset => OperatingSystem.IsMacOS()
            ? 12
            : IntPtr.Size == 8 ? 16 : 12;

        private static int SigInfoStatusOffset => OperatingSystem.IsMacOS()
            ? 20
            : SigInfoPidOffset + 8;

        private sealed class NativeSignalSet : IDisposable
        {
            private NativeSignalSet(IntPtr pointer)
            {
                Pointer = pointer;
            }

            public IntPtr Pointer { get; }

            public static NativeSignalSet CreateEmpty() => Create(signal: null);

            public static NativeSignalSet CreateWithSingleSignal(int signal) => Create(signal);

            private static NativeSignalSet Create(int? signal)
            {
                var size = OperatingSystem.IsMacOS() ? 8 : 128;
                var pointer = AllocateZeroed(size);
                try
                {
                    CheckSigsetResult(SigEmptySet(pointer), "sigemptyset");
                    if (signal is { } value)
                    {
                        CheckSigsetResult(SigAddSet(pointer, value), "sigaddset");
                    }
                    return new NativeSignalSet(pointer);
                }
                catch
                {
                    Free(pointer);
                    throw;
                }
            }

            public void Dispose() => Free(Pointer);

            private static void CheckSigsetResult(int result, string operation)
            {
                if (result == 0) return;
                var error = Marshal.GetLastPInvokeError();
                throw new System.ComponentModel.Win32Exception(error, $"posix_spawn signal setup failed in {operation}.");
            }
        }

        private sealed class PosixSpawnAttributes : IDisposable
        {
            private PosixSpawnAttributes(IntPtr pointer)
            {
                Pointer = pointer;
            }

            public IntPtr Pointer { get; }

            public static PosixSpawnAttributes Create()
            {
                var size = OperatingSystem.IsMacOS() ? IntPtr.Size : 512;
                var pointer = AllocateZeroed(size);
                var result = PosixSpawnAttrInit(pointer);
                if (result != 0)
                {
                    Free(pointer);
                    throw new System.ComponentModel.Win32Exception(result, "posix_spawnattr_init failed.");
                }
                return new PosixSpawnAttributes(pointer);
            }

            public void Dispose()
            {
                try { _ = PosixSpawnAttrDestroy(Pointer); }
                finally { Free(Pointer); }
            }
        }

        private sealed class PosixSpawnFileActions : IDisposable
        {
            private PosixSpawnFileActions(IntPtr pointer)
            {
                Pointer = pointer;
            }

            public IntPtr Pointer { get; }

            public static PosixSpawnFileActions Create()
            {
                var size = OperatingSystem.IsMacOS() ? IntPtr.Size : 256;
                var pointer = AllocateZeroed(size);
                var result = PosixSpawnFileActionsInit(pointer);
                if (result != 0)
                {
                    Free(pointer);
                    throw new System.ComponentModel.Win32Exception(result, "posix_spawn_file_actions_init failed.");
                }
                return new PosixSpawnFileActions(pointer);
            }

            public void Dispose()
            {
                try { _ = PosixSpawnFileActionsDestroy(Pointer); }
                finally { Free(Pointer); }
            }
        }

        private sealed class NativeUtf8String : IDisposable
        {
            private NativeUtf8String(IntPtr pointer)
            {
                Pointer = pointer;
            }

            public IntPtr Pointer { get; }

            public static NativeUtf8String Create(string? value)
            {
                var bytes = Encoding.UTF8.GetBytes(value ?? "");
                var pointer = AllocateZeroed(bytes.Length + 1);
                if (bytes.Length > 0)
                {
                    Marshal.Copy(bytes, 0, pointer, bytes.Length);
                }
                return new NativeUtf8String(pointer);
            }

            public void Dispose() => Free(Pointer);
        }

        private sealed class NativeStringArray : IDisposable
        {
            private readonly IntPtr[] _strings;

            private NativeStringArray(IntPtr pointer, IntPtr[] strings)
            {
                Pointer = pointer;
                _strings = strings;
            }

            public IntPtr Pointer { get; }

            public static NativeStringArray Create(IReadOnlyList<string> values)
            {
                var strings = new IntPtr[values.Count];
                var array = AllocateZeroed((values.Count + 1) * IntPtr.Size);
                try
                {
                    for (var i = 0; i < values.Count; i++)
                    {
                        var bytes = Encoding.UTF8.GetBytes(values[i]);
                        strings[i] = AllocateZeroed(bytes.Length + 1);
                        if (bytes.Length > 0)
                        {
                            Marshal.Copy(bytes, 0, strings[i], bytes.Length);
                        }
                        Marshal.WriteIntPtr(array, i * IntPtr.Size, strings[i]);
                    }
                    return new NativeStringArray(array, strings);
                }
                catch
                {
                    foreach (var value in strings)
                    {
                        if (value != IntPtr.Zero) Free(value);
                    }
                    Free(array);
                    throw;
                }
            }

            public void Dispose()
            {
                foreach (var value in _strings)
                {
                    if (value != IntPtr.Zero) Free(value);
                }
                Free(Pointer);
            }
        }

        private static IntPtr AllocateZeroed(int size)
        {
            unsafe
            {
                return (IntPtr)NativeMemory.AllocZeroed((nuint)size);
            }
        }

        private static void Free(IntPtr pointer)
        {
            unsafe
            {
                NativeMemory.Free((void*)pointer);
            }
        }

        [LibraryImport("libc", EntryPoint = "posix_spawn")]
        private static partial int PosixSpawn(ref int pid, IntPtr path, IntPtr fileActions, IntPtr attributes, IntPtr argv, IntPtr envp);

        [LibraryImport("libc", EntryPoint = "posix_spawnattr_init")]
        private static partial int PosixSpawnAttrInit(IntPtr attributes);

        [LibraryImport("libc", EntryPoint = "posix_spawnattr_destroy")]
        private static partial int PosixSpawnAttrDestroy(IntPtr attributes);

        [LibraryImport("libc", EntryPoint = "posix_spawnattr_setpgroup")]
        private static partial int PosixSpawnAttrSetProcessGroup(IntPtr attributes, int processGroup);

        [LibraryImport("libc", EntryPoint = "posix_spawnattr_setflags")]
        private static partial int PosixSpawnAttrSetFlags(IntPtr attributes, short flags);

        [LibraryImport("libc", EntryPoint = "posix_spawnattr_setsigdefault")]
        private static partial int PosixSpawnAttrSetSigDefault(IntPtr attributes, IntPtr signalSet);

        [LibraryImport("libc", EntryPoint = "posix_spawnattr_setsigmask")]
        private static partial int PosixSpawnAttrSetSigMask(IntPtr attributes, IntPtr signalSet);

        [LibraryImport("libc", EntryPoint = "sigemptyset", SetLastError = true)]
        private static partial int SigEmptySet(IntPtr signalSet);

        [LibraryImport("libc", EntryPoint = "sigaddset", SetLastError = true)]
        private static partial int SigAddSet(IntPtr signalSet, int signal);

        [LibraryImport("libc", EntryPoint = "posix_spawn_file_actions_init")]
        private static partial int PosixSpawnFileActionsInit(IntPtr actions);

        [LibraryImport("libc", EntryPoint = "posix_spawn_file_actions_destroy")]
        private static partial int PosixSpawnFileActionsDestroy(IntPtr actions);

        [LibraryImport("libc", EntryPoint = "posix_spawn_file_actions_adddup2")]
        private static partial int PosixSpawnFileActionsAddDup2(IntPtr actions, int fd, int newFd);

        [LibraryImport("libc", EntryPoint = "posix_spawn_file_actions_addclose")]
        private static partial int PosixSpawnFileActionsAddClose(IntPtr actions, int fd);

        [LibraryImport("libc", EntryPoint = "posix_spawn_file_actions_addchdir")]
        private static partial int PosixSpawnFileActionsAddChdir(IntPtr actions, IntPtr path);

        [LibraryImport("libc", EntryPoint = "posix_spawn_file_actions_addchdir_np")]
        private static partial int PosixSpawnFileActionsAddChdirNp(IntPtr actions, IntPtr path);

        [LibraryImport("libc", EntryPoint = "waitpid", SetLastError = true)]
        private static partial int UnixWaitPid(int pid, out int status, int options);

        [LibraryImport("libc", EntryPoint = "waitid", SetLastError = true)]
        private static partial int UnixWaitId(int idType, int id, IntPtr info, int options);

        [LibraryImport("libc", EntryPoint = "kill", SetLastError = true)]
        private static partial int UnixKill(int pid, int signal);

        [LibraryImport("libc", EntryPoint = "getpgrp")]
        private static partial int UnixGetProcessGroup();
    }
}
