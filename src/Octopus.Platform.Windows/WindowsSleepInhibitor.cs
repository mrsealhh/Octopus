using System.Runtime.InteropServices;

namespace Octopus.Platform.Windows;

/// <summary>
/// Prevents idle system sleep on Windows using kernel32 power requests (<c>PowerCreateRequest</c> /
/// <c>PowerSetRequest</c> / <c>PowerClearRequest</c>). Unlike <c>SetThreadExecutionState</c>, power request handles
/// are process-wide rather than thread-affine, remain visible in <c>powercfg /requests</c>, allow the display to dim
/// and explicit sleep/lid close to proceed, and are automatically cleared by Windows if the process exits.
/// </summary>
public sealed class WindowsSleepInhibitor : ISleepInhibitor
{
    internal const int PowerRequestSystemRequired = 1;
    internal const int PowerRequestExecutionRequired = 3;

    private readonly object _gate = new();
    private readonly IWindowsPowerRequestBackend _backend;
    private IntPtr _handle;
    private bool _hasSystemRequest;
    private bool _hasExecutionRequest;
    private string? _activeReason;
    private bool _disposed;

    public WindowsSleepInhibitor()
        : this(backend: null)
    {
    }

    internal WindowsSleepInhibitor(IWindowsPowerRequestBackend? backend)
    {
        _backend = backend ?? Win32PowerRequestBackend.Instance;
    }

    public bool IsSupported
    {
        get
        {
            lock (_gate)
            {
                return !_disposed && _backend.IsAvailable;
            }
        }
    }

    public bool IsActive
    {
        get
        {
            lock (_gate)
            {
                return !_disposed && _handle != IntPtr.Zero && (_hasSystemRequest || _hasExecutionRequest);
            }
        }
    }

    public bool SetActive(bool active, string? reason = null)
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return !active;
            }

            if (!active)
            {
                return ReleaseLocked();
            }

            if (!_backend.IsAvailable)
            {
                return false;
            }

            var effectiveReason = string.IsNullOrWhiteSpace(reason) ? ISleepInhibitor.DefaultReason : reason.Trim();
            if (_handle != IntPtr.Zero && (_hasSystemRequest || _hasExecutionRequest))
            {
                if (string.Equals(_activeReason, effectiveReason, StringComparison.Ordinal))
                {
                    return true;
                }

                // Swap seamlessly so there is no uninhibited gap while updating the diagnostic reason.
                if (TryAcquireHandle(effectiveReason, out var nextHandle, out var nextSystem, out var nextExecution))
                {
                    var prevHandle = _handle;
                    var prevSystem = _hasSystemRequest;
                    var prevExecution = _hasExecutionRequest;

                    _handle = nextHandle;
                    _hasSystemRequest = nextSystem;
                    _hasExecutionRequest = nextExecution;
                    _activeReason = effectiveReason;

                    ReleaseHandle(prevHandle, prevSystem, prevExecution);
                    return true;
                }

                return true;
            }

            if (!TryAcquireHandle(effectiveReason, out var handle, out var hasSystem, out var hasExecution))
            {
                return false;
            }

            _handle = handle;
            _hasSystemRequest = hasSystem;
            _hasExecutionRequest = hasExecution;
            _activeReason = effectiveReason;
            return true;
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }
            _disposed = true;
            ReleaseLocked();
        }
    }

    private bool TryAcquireHandle(string reason, out IntPtr handle, out bool hasSystem, out bool hasExecution)
    {
        handle = _backend.CreateRequest(reason);
        hasSystem = false;
        hasExecution = false;
        if (handle == IntPtr.Zero)
        {
            return false;
        }

        // SystemRequired covers classic S3 idle sleep; ExecutionRequired covers Modern Standby (S0ix) laptops.
        hasSystem = _backend.SetRequest(handle, PowerRequestSystemRequired);
        hasExecution = _backend.SetRequest(handle, PowerRequestExecutionRequired);
        if (!hasSystem && !hasExecution)
        {
            _backend.CloseHandle(handle);
            handle = IntPtr.Zero;
            return false;
        }

        return true;
    }

    private bool ReleaseLocked()
    {
        if (_handle == IntPtr.Zero)
        {
            _hasSystemRequest = false;
            _hasExecutionRequest = false;
            _activeReason = null;
            return true;
        }

        var handle = _handle;
        var hasSystem = _hasSystemRequest;
        var hasExecution = _hasExecutionRequest;

        _handle = IntPtr.Zero;
        _hasSystemRequest = false;
        _hasExecutionRequest = false;
        _activeReason = null;

        return ReleaseHandle(handle, hasSystem, hasExecution);
    }

    private bool ReleaseHandle(IntPtr handle, bool hasSystem, bool hasExecution)
    {
        var ok = true;
        if (hasSystem)
        {
            ok &= _backend.ClearRequest(handle, PowerRequestSystemRequired);
        }
        if (hasExecution)
        {
            ok &= _backend.ClearRequest(handle, PowerRequestExecutionRequired);
        }
        ok &= _backend.CloseHandle(handle);
        return ok;
    }

    internal interface IWindowsPowerRequestBackend
    {
        bool IsAvailable { get; }
        IntPtr CreateRequest(string reason);
        bool SetRequest(IntPtr handle, int requestType);
        bool ClearRequest(IntPtr handle, int requestType);
        bool CloseHandle(IntPtr handle);
    }

    private sealed class Win32PowerRequestBackend : IWindowsPowerRequestBackend
    {
        private const uint PowerRequestContextVersion = 0;
        private const uint PowerRequestContextSimpleString = 0x00000001;
        private static readonly IntPtr InvalidHandleValue = new(-1);

        public static Win32PowerRequestBackend Instance { get; } = new();

        public bool IsAvailable => OperatingSystem.IsWindows();

        public unsafe IntPtr CreateRequest(string reason)
        {
            if (!IsAvailable)
            {
                return IntPtr.Zero;
            }

            try
            {
                fixed (char* reasonPtr = reason)
                {
                    var context = new ReasonContext
                    {
                        Version = PowerRequestContextVersion,
                        Flags = PowerRequestContextSimpleString,
                        SimpleReasonString = reasonPtr,
                    };
                    var handle = PowerCreateRequest(ref context);
                    return handle == InvalidHandleValue ? IntPtr.Zero : handle;
                }
            }
            catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException)
            {
                return IntPtr.Zero;
            }
        }

        public bool SetRequest(IntPtr handle, int requestType)
        {
            if (!IsAvailable || handle == IntPtr.Zero)
            {
                return false;
            }

            try
            {
                return PowerSetRequest(handle, requestType);
            }
            catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException)
            {
                return false;
            }
        }

        public bool ClearRequest(IntPtr handle, int requestType)
        {
            if (!IsAvailable || handle == IntPtr.Zero)
            {
                return false;
            }

            try
            {
                return PowerClearRequest(handle, requestType);
            }
            catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException)
            {
                return false;
            }
        }

        public bool CloseHandle(IntPtr handle)
        {
            if (!IsAvailable || handle == IntPtr.Zero)
            {
                return false;
            }

            try
            {
                return NativeCloseHandle(handle);
            }
            catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException)
            {
                return false;
            }
        }

        // Matches Win32 COUNTED_REASON_CONTEXT / REASON_CONTEXT (32 bytes on 64-bit, 24 bytes on 32-bit) as a pure
        // blittable struct so NativeAOT requires no runtime marshalling stubs.
        [StructLayout(LayoutKind.Sequential)]
        private unsafe struct ReasonContext
        {
            public uint Version;
            public uint Flags;
            public char* SimpleReasonString;
            private readonly uint _detailedResourceId;
            private readonly uint _detailedStringCount;
            private readonly nint _detailedStrings;
        }

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern IntPtr PowerCreateRequest(ref ReasonContext context);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool PowerSetRequest(IntPtr powerRequest, int requestType);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool PowerClearRequest(IntPtr powerRequest, int requestType);

        [DllImport("kernel32.dll", EntryPoint = "CloseHandle", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool NativeCloseHandle(IntPtr hObject);
    }
}
