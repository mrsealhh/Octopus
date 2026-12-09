using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace Octopus.Platform;

public sealed partial class OwnedProcess
{
    private sealed partial class WindowsOwnedProcessBackend : IOwnedProcessBackend
    {
        private const int JobObjectExtendedLimitInformationClass = 9;
        private const uint JobObjectLimitKillOnJobClose = 0x00002000;
        private const uint CreateSuspended = 0x00000004;
        private const uint CreateNoWindow = 0x08000000;
        private const uint CreateUnicodeEnvironment = 0x00000400;
        private const uint StartfUseStdHandles = 0x00000100;
        private const uint ExtendedStartupInfoPresent = 0x00080000;
        private const uint ProcThreadAttributeHandleList = 0x00020002;
        private const uint HandleFlagInherit = 0x00000001;
        private const uint DuplicateSameAccess = 0x00000002;
        private const uint Infinite = 0xFFFFFFFF;

        private readonly object _jobGate = new();
        private readonly object _exitGate = new();
        private readonly TaskCompletionSource _exitedCompletion = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly SafeKernelHandle _processHandle;
        private readonly Stream _standardInput;
        private readonly Stream _standardOutput;
        private readonly Stream _standardError;
        private SafeKernelHandle? _job;
        private RegisteredWaitHandle? _exitRegistration;
        private ProcessExitWaitHandle? _exitWaitHandle;
        private int _exited;
        private int? _exitCode;
        private int _stdinClosed;
        private int _disposed;

        private WindowsOwnedProcessBackend(
            int pid,
            SafeKernelHandle processHandle,
            SafeKernelHandle job,
            Stream standardInput,
            Stream standardOutput,
            Stream standardError)
        {
            Id = pid;
            _processHandle = processHandle;
            _job = job;
            _standardInput = standardInput;
            _standardOutput = standardOutput;
            _standardError = standardError;
        }

        public static WindowsOwnedProcessBackend Start(ProcessStartInfo startInfo)
        {
            SafeFileHandle? stdinChild = null;
            SafeFileHandle? stdinParent = null;
            SafeFileHandle? stdoutChild = null;
            SafeFileHandle? stdoutParent = null;
            SafeFileHandle? stderrChild = null;
            SafeFileHandle? stderrParent = null;
            SafeKernelHandle? job = null;
            SafeKernelHandle? processHandle = null;
            SafeKernelHandle? threadHandle = null;
            Stream? stdin = null;
            Stream? stdout = null;
            Stream? stderr = null;
            var completed = false;
            ProcessInformation processInformation = default;
            var attributeList = IntPtr.Zero;
            var inheritedHandleList = IntPtr.Zero;
            var attributeListInitialized = false;

            try
            {
                CreatePipePair(out var stdinChildHandle, out var stdinParentHandle);
                stdinChild = stdinChildHandle;
                stdinParent = stdinParentHandle;
                CreatePipePair(out var stdoutParentHandle, out var stdoutChildHandle);
                stdoutParent = stdoutParentHandle;
                stdoutChild = stdoutChildHandle;
                CreatePipePair(out var stderrParentHandle, out var stderrChildHandle);
                stderrParent = stderrParentHandle;
                stderrChild = stderrChildHandle;

                MakeNonInheritable(stdinParentHandle);
                MakeNonInheritable(stdoutParentHandle);
                MakeNonInheritable(stderrParentHandle);
                job = CreateConfiguredJob();

                var commandLine = IntPtr.Zero;
                var environment = IntPtr.Zero;
                try
                {
                    commandLine = AllocateUnicode(BuildCommandLine(startInfo) + '\0');
                    environment = AllocateUnicode(BuildEnvironmentBlock(startInfo));
                    var attributeListSize = nuint.Zero;
                    _ = InitializeProcThreadAttributeList(IntPtr.Zero, 1, 0, ref attributeListSize);
                    if (attributeListSize == 0 || attributeListSize > int.MaxValue)
                    {
                        throw new InvalidOperationException("InitializeProcThreadAttributeList did not report a valid attribute-list size.");
                    }
                    attributeList = Marshal.AllocHGlobal((int)attributeListSize);
                    if (!InitializeProcThreadAttributeList(attributeList, 1, 0, ref attributeListSize))
                    {
                        throw new System.ComponentModel.Win32Exception(Marshal.GetLastPInvokeError(), "InitializeProcThreadAttributeList failed.");
                    }
                    attributeListInitialized = true;

                    inheritedHandleList = Marshal.AllocHGlobal(IntPtr.Size * 3);
                    Marshal.WriteIntPtr(inheritedHandleList, 0, stdinChildHandle.DangerousGetHandle());
                    Marshal.WriteIntPtr(inheritedHandleList, IntPtr.Size, stdoutChildHandle.DangerousGetHandle());
                    Marshal.WriteIntPtr(inheritedHandleList, IntPtr.Size * 2, stderrChildHandle.DangerousGetHandle());
                    if (!UpdateProcThreadAttribute(
                            attributeList,
                            0,
                            ProcThreadAttributeHandleList,
                            inheritedHandleList,
                            (nuint)(IntPtr.Size * 3),
                            IntPtr.Zero,
                            IntPtr.Zero))
                    {
                        throw new System.ComponentModel.Win32Exception(Marshal.GetLastPInvokeError(), "UpdateProcThreadAttribute failed.");
                    }

                    var startup = new StartupInfoEx
                    {
                        StartupInfo = new StartupInfo
                        {
                            Cb = Marshal.SizeOf<StartupInfoEx>(),
                            Flags = StartfUseStdHandles,
                            StdInput = stdinChildHandle.DangerousGetHandle(),
                            StdOutput = stdoutChildHandle.DangerousGetHandle(),
                            StdError = stderrChildHandle.DangerousGetHandle(),
                        },
                        AttributeList = attributeList,
                    };
                    if (!CreateProcessW(
                            IntPtr.Zero,
                            commandLine,
                            IntPtr.Zero,
                            IntPtr.Zero,
                            true,
                            CreateSuspended | CreateNoWindow | CreateUnicodeEnvironment | ExtendedStartupInfoPresent,
                            environment,
                            string.IsNullOrWhiteSpace(startInfo.WorkingDirectory) ? null : startInfo.WorkingDirectory,
                            ref startup,
                            out processInformation))
                    {
                        throw new System.ComponentModel.Win32Exception(Marshal.GetLastPInvokeError(), $"CreateProcess failed for '{startInfo.FileName}'.");
                    }
                    processHandle = new SafeKernelHandle(processInformation.ProcessHandle);
                    threadHandle = new SafeKernelHandle(processInformation.ThreadHandle);

                    if (!AssignProcessToJobObject(job.DangerousGetHandle(), processHandle.DangerousGetHandle()))
                    {
                        throw new System.ComponentModel.Win32Exception(Marshal.GetLastPInvokeError(), "AssignProcessToJobObject failed.");
                    }

                    stdinChildHandle.Dispose();
                    stdoutChildHandle.Dispose();
                    stderrChildHandle.Dispose();
                    stdin = TransferToStream(ref stdinParent, FileAccess.Write);
                    stdout = TransferToStream(ref stdoutParent, FileAccess.Read);
                    stderr = TransferToStream(ref stderrParent, FileAccess.Read);

                    if (ResumeThread(threadHandle.DangerousGetHandle()) == uint.MaxValue)
                    {
                        throw new System.ComponentModel.Win32Exception(Marshal.GetLastPInvokeError(), "ResumeThread failed.");
                    }
                    threadHandle.Dispose();
                    threadHandle = null;
                }
                finally
                {
                    Marshal.FreeHGlobal(commandLine);
                    Marshal.FreeHGlobal(environment);
                    if (attributeListInitialized)
                    {
                        DeleteProcThreadAttributeList(attributeList);
                    }
                    if (inheritedHandleList != IntPtr.Zero)
                    {
                        Marshal.FreeHGlobal(inheritedHandleList);
                        inheritedHandleList = IntPtr.Zero;
                    }
                    if (attributeList != IntPtr.Zero)
                    {
                        Marshal.FreeHGlobal(attributeList);
                        attributeList = IntPtr.Zero;
                    }
                }

                var backend = new WindowsOwnedProcessBackend(processInformation.ProcessId, processHandle, job, stdin, stdout, stderr);
                processHandle = null;
                job = null;
                stdin = null;
                stdout = null;
                stderr = null;
                try
                {
                    backend.StartWaiter();
                }
                catch
                {
                    backend.Dispose();
                    throw;
                }
                completed = true;
                return backend;
            }
            finally
            {
                if (!completed)
                {
                    if (processHandle is not null)
                    {
                        TryTerminateProcess(processHandle, 1);
                        TryWaitForProcess(processHandle, 1000);
                    }
                    try { stdin?.Dispose(); } catch { }
                    try { stdout?.Dispose(); } catch { }
                    try { stderr?.Dispose(); } catch { }
                }
                stdinChild?.Dispose();
                stdoutChild?.Dispose();
                stderrChild?.Dispose();
                stdinParent?.Dispose();
                stdoutParent?.Dispose();
                stderrParent?.Dispose();
                threadHandle?.Dispose();
                processHandle?.Dispose();
                job?.Dispose();
            }
        }

        public event Action? Exited;
        public int Id { get; }
        public Stream StandardInput => _standardInput;
        public Stream StandardOutput => _standardOutput;
        public Stream StandardError => _standardError;
        public bool HasExited => Volatile.Read(ref _exited) != 0;
        public int? ExitCode => HasExited ? _exitCode : null;
        public int? ExitSignal => null;

        public Task WaitForExitAsync(CancellationToken cancellationToken) =>
            _exitedCompletion.Task.WaitAsync(cancellationToken);

        public async Task TerminateGroupAsync(TimeSpan gracePeriod, CancellationToken cancellationToken)
        {
            var terminated = CloseJob(terminate: true);
            if (!terminated)
            {
                TryTerminateProcess(_processHandle, 1);
            }
            using var timeout = new CancellationTokenSource(BoundedExitWaitTimeout(gracePeriod));
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token, cancellationToken);
            try { await WaitForExitAsync(linked.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) { }
        }

        public void CloseStandardInput()
        {
            if (Interlocked.Exchange(ref _stdinClosed, 1) != 0) return;
            try { _standardInput.Dispose(); } catch { }
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            RegisteredWaitHandle? exitRegistration;
            ProcessExitWaitHandle? exitWaitHandle;
            lock (_exitGate)
            {
                exitRegistration = _exitRegistration;
                exitWaitHandle = _exitWaitHandle;
                _exitRegistration = null;
                _exitWaitHandle = null;
            }
            UnregisterAndDisposeExitWaiter(exitRegistration, exitWaitHandle);
            CloseJob(terminate: true);
            CloseStandardInput();
            try { _standardOutput.Dispose(); } catch { }
            try { _standardError.Dispose(); } catch { }
            if (!HasExited)
            {
                TryTerminateProcess(_processHandle, 1);
            }
            _processHandle.Dispose();
            CompleteExit(null);
        }

        private void StartWaiter()
        {
            ProcessExitWaitHandle? waitHandle = new(DuplicateProcessWaitHandle(_processHandle));
            try
            {
                lock (_exitGate)
                {
                    if (Volatile.Read(ref _disposed) != 0) return;
                    var registration = ThreadPool.RegisterWaitForSingleObject(
                        waitHandle,
                        static (state, _) => ((WindowsOwnedProcessBackend)state!).OnProcessWaitSignaled(),
                        this,
                        Infinite,
                        executeOnlyOnce: true);
                    _exitWaitHandle = waitHandle;
                    waitHandle = null;
                    _exitRegistration = registration;
                }
            }
            finally
            {
                waitHandle?.Dispose();
            }
        }

        private void OnProcessWaitSignaled()
        {
            RegisteredWaitHandle? exitRegistration;
            ProcessExitWaitHandle? exitWaitHandle;
            lock (_exitGate)
            {
                exitRegistration = _exitRegistration;
                exitWaitHandle = _exitWaitHandle;
                _exitRegistration = null;
                _exitWaitHandle = null;
            }
            if (exitRegistration is not null || exitWaitHandle is not null)
            {
                _ = ThreadPool.QueueUserWorkItem(
                    static state => UnregisterAndDisposeExitWaiter(state.Registration, state.WaitHandle),
                    (Registration: exitRegistration, WaitHandle: exitWaitHandle),
                    preferLocal: false);
            }
            CompleteExit(TryGetExitCodeProcess(_processHandle, out var exitCode) ? (int)exitCode : null);
        }

        private static void UnregisterAndDisposeExitWaiter(
            RegisteredWaitHandle? exitRegistration,
            ProcessExitWaitHandle? exitWaitHandle)
        {
            if (exitRegistration is not null)
            {
                try
                {
                    using var unregistered = new ManualResetEvent(false);
                    if (exitRegistration.Unregister(unregistered))
                    {
                        _ = unregistered.WaitOne();
                    }
                }
                catch { }
            }
            try { exitWaitHandle?.Dispose(); } catch { }
        }

        private void CompleteExit(int? exitCode)
        {
            lock (_exitGate)
            {
                if (Volatile.Read(ref _exited) != 0) return;
                _exitCode = exitCode;
                Volatile.Write(ref _exited, 1);
            }
            _exitedCompletion.TrySetResult();
            try { Exited?.Invoke(); } catch { }
        }

        private static SafeWaitHandle DuplicateProcessWaitHandle(SafeKernelHandle processHandle)
        {
            var added = false;
            try
            {
                processHandle.DangerousAddRef(ref added);
                var currentProcess = GetCurrentProcess();
                if (!DuplicateHandle(
                        currentProcess,
                        processHandle.DangerousGetHandle(),
                        currentProcess,
                        out var duplicate,
                        0,
                        false,
                        DuplicateSameAccess))
                {
                    throw new System.ComponentModel.Win32Exception(Marshal.GetLastPInvokeError(), "DuplicateHandle failed.");
                }
                return new SafeWaitHandle(duplicate, ownsHandle: true);
            }
            finally
            {
                if (added) processHandle.DangerousRelease();
            }
        }

        private static bool TryTerminateProcess(SafeKernelHandle processHandle, uint exitCode)
        {
            var added = false;
            try
            {
                processHandle.DangerousAddRef(ref added);
                return TerminateProcess(processHandle.DangerousGetHandle(), exitCode);
            }
            catch (ObjectDisposedException)
            {
                return false;
            }
            finally
            {
                if (added) processHandle.DangerousRelease();
            }
        }

        private static bool TryWaitForProcess(SafeKernelHandle processHandle, uint milliseconds)
        {
            var added = false;
            try
            {
                processHandle.DangerousAddRef(ref added);
                return WaitForSingleObject(processHandle.DangerousGetHandle(), milliseconds) == 0;
            }
            catch (ObjectDisposedException)
            {
                return false;
            }
            finally
            {
                if (added) processHandle.DangerousRelease();
            }
        }

        private static bool TryGetExitCodeProcess(SafeKernelHandle processHandle, out uint exitCode)
        {
            exitCode = 0;
            var added = false;
            try
            {
                processHandle.DangerousAddRef(ref added);
                return GetExitCodeProcess(processHandle.DangerousGetHandle(), out exitCode);
            }
            catch (ObjectDisposedException)
            {
                return false;
            }
            finally
            {
                if (added) processHandle.DangerousRelease();
            }
        }

        private sealed class ProcessExitWaitHandle : WaitHandle
        {
            public ProcessExitWaitHandle(SafeWaitHandle handle)
            {
                SafeWaitHandle = handle;
            }
        }

        private bool CloseJob(bool terminate)
        {
            SafeKernelHandle? job;
            lock (_jobGate)
            {
                job = _job;
                _job = null;
            }
            if (job is null) return false;
            var terminated = false;
            try
            {
                if (terminate)
                {
                    terminated = TerminateJobObject(job.DangerousGetHandle(), 1);
                }
            }
            finally
            {
                job.Dispose();
            }
            return terminated;
        }

        private static SafeKernelHandle CreateConfiguredJob()
        {
            var rawJob = CreateJobObjectW(IntPtr.Zero, IntPtr.Zero);
            if (rawJob == IntPtr.Zero)
            {
                throw new System.ComponentModel.Win32Exception(Marshal.GetLastPInvokeError(), "CreateJobObject failed.");
            }
            var job = new SafeKernelHandle(rawJob);
            var limits = new JobObjectExtendedLimitInformation
            {
                BasicLimitInformation = new JobObjectBasicLimitInformation
                {
                    LimitFlags = JobObjectLimitKillOnJobClose,
                },
            };
            var size = Marshal.SizeOf<JobObjectExtendedLimitInformation>();
            var limitsPtr = Marshal.AllocHGlobal(size);
            try
            {
                Marshal.StructureToPtr(limits, limitsPtr, fDeleteOld: false);
                if (!SetInformationJobObject(job.DangerousGetHandle(), JobObjectExtendedLimitInformationClass, limitsPtr, (uint)size))
                {
                    throw new System.ComponentModel.Win32Exception(Marshal.GetLastPInvokeError(), "SetInformationJobObject failed.");
                }
                return job;
            }
            catch
            {
                job.Dispose();
                throw;
            }
            finally
            {
                Marshal.FreeHGlobal(limitsPtr);
            }
        }

        private static void CreatePipePair(out SafeFileHandle readHandle, out SafeFileHandle writeHandle)
        {
            var attributes = new SecurityAttributes
            {
                Length = Marshal.SizeOf<SecurityAttributes>(),
                InheritHandle = 1,
            };
            if (!CreatePipe(out var read, out var write, ref attributes, 0))
            {
                throw new System.ComponentModel.Win32Exception(Marshal.GetLastPInvokeError(), "CreatePipe failed.");
            }
            readHandle = new SafeFileHandle(read, ownsHandle: true);
            writeHandle = new SafeFileHandle(write, ownsHandle: true);
        }

        private static void MakeNonInheritable(SafeFileHandle handle)
        {
            if (!SetHandleInformation(handle.DangerousGetHandle(), HandleFlagInherit, 0))
            {
                throw new System.ComponentModel.Win32Exception(Marshal.GetLastPInvokeError(), "SetHandleInformation failed.");
            }
        }

        private static Stream TransferToStream(ref SafeFileHandle? handle, FileAccess access)
        {
            var owned = handle ?? throw new ObjectDisposedException(nameof(SafeFileHandle));
            try
            {
                var stream = new FileStream(owned, access, bufferSize: 4096, isAsync: false);
                handle = null;
                return stream;
            }
            catch
            {
                owned.Dispose();
                handle = null;
                throw;
            }
        }

        private static IntPtr AllocateUnicode(string value)
        {
            var chars = value.ToCharArray();
            var pointer = Marshal.AllocHGlobal(chars.Length * 2);
            Marshal.Copy(chars, 0, pointer, chars.Length);
            return pointer;
        }

        private static string BuildEnvironmentBlock(ProcessStartInfo startInfo)
        {
            var builder = new StringBuilder();
            foreach (var (key, value) in startInfo.Environment.OrderBy(pair => pair.Key, StringComparer.OrdinalIgnoreCase))
            {
                if (value is null || key.Contains('=', StringComparison.Ordinal)) continue;
                builder.Append(key).Append('=').Append(value).Append('\0');
            }
            if (builder.Length == 0) return "\0\0";
            builder.Append('\0');
            return builder.ToString();
        }

        private static string BuildCommandLine(ProcessStartInfo startInfo)
        {
            var builder = new StringBuilder();
            AppendQuoted(builder, startInfo.FileName);
            foreach (var argument in startInfo.ArgumentList)
            {
                builder.Append(' ');
                AppendQuoted(builder, argument);
            }
            return builder.ToString();
        }

        private static void AppendQuoted(StringBuilder builder, string value)
        {
            var quote = value.Length == 0 || value.Any(char.IsWhiteSpace) || value.Contains('"');
            if (!quote)
            {
                builder.Append(value);
                return;
            }
            builder.Append('"');
            var backslashes = 0;
            foreach (var c in value)
            {
                if (c == '\\')
                {
                    backslashes++;
                    continue;
                }
                if (c == '"')
                {
                    builder.Append('\\', backslashes * 2 + 1).Append('"');
                }
                else
                {
                    builder.Append('\\', backslashes).Append(c);
                }
                backslashes = 0;
            }
            builder.Append('\\', backslashes * 2).Append('"');
        }

        [LibraryImport("kernel32.dll", EntryPoint = "GetCurrentProcess")]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        private static partial IntPtr GetCurrentProcess();

        [LibraryImport("kernel32.dll", EntryPoint = "DuplicateHandle", SetLastError = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static partial bool DuplicateHandle(
            IntPtr sourceProcessHandle,
            IntPtr sourceHandle,
            IntPtr targetProcessHandle,
            out IntPtr targetHandle,
            uint desiredAccess,
            [MarshalAs(UnmanagedType.Bool)] bool inheritHandle,
            uint options);

        [LibraryImport("kernel32.dll", EntryPoint = "CreatePipe", SetLastError = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static partial bool CreatePipe(out IntPtr readPipe, out IntPtr writePipe, ref SecurityAttributes pipeAttributes, uint size);

        [LibraryImport("kernel32.dll", EntryPoint = "SetHandleInformation", SetLastError = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static partial bool SetHandleInformation(IntPtr handle, uint mask, uint flags);

        [LibraryImport("kernel32.dll", EntryPoint = "CreateProcessW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static partial bool CreateProcessW(
            IntPtr applicationName,
            IntPtr commandLine,
            IntPtr processAttributes,
            IntPtr threadAttributes,
            [MarshalAs(UnmanagedType.Bool)] bool inheritHandles,
            uint creationFlags,
            IntPtr environment,
            string? currentDirectory,
            ref StartupInfoEx startupInfo,
            out ProcessInformation processInformation);

        [LibraryImport("kernel32.dll", EntryPoint = "InitializeProcThreadAttributeList", SetLastError = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static partial bool InitializeProcThreadAttributeList(IntPtr attributeList, uint attributeCount, uint flags, ref nuint size);

        [LibraryImport("kernel32.dll", EntryPoint = "UpdateProcThreadAttribute", SetLastError = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static partial bool UpdateProcThreadAttribute(
            IntPtr attributeList,
            uint flags,
            nuint attribute,
            IntPtr value,
            nuint size,
            IntPtr previousValue,
            IntPtr returnSize);

        [LibraryImport("kernel32.dll", EntryPoint = "DeleteProcThreadAttributeList", SetLastError = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        private static partial void DeleteProcThreadAttributeList(IntPtr attributeList);

        [LibraryImport("kernel32.dll", EntryPoint = "CreateJobObjectW", SetLastError = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        private static partial IntPtr CreateJobObjectW(IntPtr jobAttributes, IntPtr name);

        [LibraryImport("kernel32.dll", EntryPoint = "SetInformationJobObject", SetLastError = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static partial bool SetInformationJobObject(IntPtr job, int jobObjectInfoClass, IntPtr jobObjectInfo, uint jobObjectInfoLength);

        [LibraryImport("kernel32.dll", EntryPoint = "AssignProcessToJobObject", SetLastError = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static partial bool AssignProcessToJobObject(IntPtr job, IntPtr process);

        [LibraryImport("kernel32.dll", EntryPoint = "ResumeThread", SetLastError = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        private static partial uint ResumeThread(IntPtr thread);

        [LibraryImport("kernel32.dll", EntryPoint = "TerminateProcess", SetLastError = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static partial bool TerminateProcess(IntPtr process, uint exitCode);

        [LibraryImport("kernel32.dll", EntryPoint = "TerminateJobObject", SetLastError = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static partial bool TerminateJobObject(IntPtr job, uint exitCode);

        [LibraryImport("kernel32.dll", EntryPoint = "WaitForSingleObject", SetLastError = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        private static partial uint WaitForSingleObject(IntPtr handle, uint milliseconds);

        [LibraryImport("kernel32.dll", EntryPoint = "GetExitCodeProcess", SetLastError = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static partial bool GetExitCodeProcess(IntPtr process, out uint exitCode);

        [StructLayout(LayoutKind.Sequential)]
        private struct SecurityAttributes
        {
            public int Length;
            public IntPtr SecurityDescriptor;
            public int InheritHandle;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct StartupInfo
        {
            public int Cb;
            public IntPtr Reserved;
            public IntPtr Desktop;
            public IntPtr Title;
            public uint X;
            public uint Y;
            public uint XSize;
            public uint YSize;
            public uint XCountChars;
            public uint YCountChars;
            public uint FillAttribute;
            public uint Flags;
            public ushort ShowWindow;
            public ushort Reserved2;
            public IntPtr Reserved3;
            public IntPtr StdInput;
            public IntPtr StdOutput;
            public IntPtr StdError;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct StartupInfoEx
        {
            public StartupInfo StartupInfo;
            public IntPtr AttributeList;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct ProcessInformation
        {
            public IntPtr ProcessHandle;
            public IntPtr ThreadHandle;
            public int ProcessId;
            public int ThreadId;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct JobObjectBasicLimitInformation
        {
            public long PerProcessUserTimeLimit;
            public long PerJobUserTimeLimit;
            public uint LimitFlags;
            public nuint MinimumWorkingSetSize;
            public nuint MaximumWorkingSetSize;
            public uint ActiveProcessLimit;
            public nuint Affinity;
            public uint PriorityClass;
            public uint SchedulingClass;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct IoCounters
        {
            public ulong ReadOperationCount;
            public ulong WriteOperationCount;
            public ulong OtherOperationCount;
            public ulong ReadTransferCount;
            public ulong WriteTransferCount;
            public ulong OtherTransferCount;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct JobObjectExtendedLimitInformation
        {
            public JobObjectBasicLimitInformation BasicLimitInformation;
            public IoCounters IoInfo;
            public nuint ProcessMemoryLimit;
            public nuint JobMemoryLimit;
            public nuint PeakProcessMemoryUsed;
            public nuint PeakJobMemoryUsed;
        }

        private sealed partial class SafeKernelHandle : SafeHandle
        {
            public SafeKernelHandle(IntPtr handle) : base(IntPtr.Zero, ownsHandle: true)
            {
                this.handle = handle;
            }

            public override bool IsInvalid => handle == IntPtr.Zero || handle == new IntPtr(-1);

            protected override bool ReleaseHandle() => CloseHandle(handle);

            [LibraryImport("kernel32.dll", EntryPoint = "CloseHandle", SetLastError = true)]
            [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
            [return: MarshalAs(UnmanagedType.Bool)]
            private static partial bool CloseHandle(IntPtr handle);
        }
    }
}
