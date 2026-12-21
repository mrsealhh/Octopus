using System.Diagnostics.CodeAnalysis;
using System.Runtime.InteropServices;

namespace Octopus.Platform.MacOS;

/// <summary>
/// Prevents idle system sleep on macOS using IOKit's <c>PreventUserIdleSystemSleep</c> assertion
/// (<c>IOPMAssertionCreateWithName</c> / <c>IOPMAssertionRelease</c>). The display may still dim and closing the
/// laptop lid still puts the Mac to sleep. Assertions are tied to this process by <c>powerd</c> so they are also
/// released automatically if the process terminates unexpectedly.
/// </summary>
public sealed class MacSleepInhibitor : ISleepInhibitor
{
    public const string AssertionTypePreventUserIdleSystemSleep = "PreventUserIdleSystemSleep";

    private readonly object _gate = new();
    private readonly IMacPowerAssertionBackend _backend;
    private uint? _assertionId;
    private string? _activeReason;
    private bool _disposed;

    public MacSleepInhibitor()
        : this(backend: null)
    {
    }

    internal MacSleepInhibitor(IMacPowerAssertionBackend? backend)
    {
        _backend = backend ?? IoKitPowerAssertionBackend.Instance;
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
                return !_disposed && _assertionId.HasValue;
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
            if (_assertionId.HasValue)
            {
                if (string.Equals(_activeReason, effectiveReason, StringComparison.Ordinal))
                {
                    return true;
                }

                // Swap seamlessly so there is no uninhibited gap while updating the diagnostic reason.
                if (_backend.TryCreate(AssertionTypePreventUserIdleSystemSleep, effectiveReason, out var replacementId))
                {
                    var previousId = _assertionId.Value;
                    _assertionId = replacementId;
                    _activeReason = effectiveReason;
                    _backend.Release(previousId);
                    return true;
                }

                // Keep the existing active assertion if creating the replacement failed.
                return true;
            }

            if (!_backend.TryCreate(AssertionTypePreventUserIdleSystemSleep, effectiveReason, out var id))
            {
                return false;
            }

            _assertionId = id;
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

    private bool ReleaseLocked()
    {
        if (!_assertionId.HasValue)
        {
            return true;
        }

        var id = _assertionId.Value;
        _assertionId = null;
        _activeReason = null;
        return _backend.Release(id);
    }

    internal interface IMacPowerAssertionBackend
    {
        bool IsAvailable { get; }
        bool TryCreate(string assertionType, string reason, out uint assertionId);
        bool Release(uint assertionId);
    }

    private sealed class IoKitPowerAssertionBackend : IMacPowerAssertionBackend
    {
        private const string IoKitFramework = "/System/Library/Frameworks/IOKit.framework/IOKit";
        private const string CoreFoundationFramework = "/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation";
        private const uint IoPmAssertionLevelOn = 255;
        private const uint CfStringEncodingUtf8 = 0x08000100;
        private const int IoReturnSuccess = 0;

        public static IoKitPowerAssertionBackend Instance { get; } = new();

        public bool IsAvailable { get; }

        private IoKitPowerAssertionBackend()
        {
            IsAvailable = OperatingSystem.IsMacOS()
                && NativeLibrary.TryLoad(IoKitFramework, out _)
                && NativeLibrary.TryLoad(CoreFoundationFramework, out _);
        }

        public bool TryCreate(string assertionType, string reason, out uint assertionId)
        {
            assertionId = 0;
            if (!IsAvailable)
            {
                return false;
            }

            var typeRef = IntPtr.Zero;
            var reasonRef = IntPtr.Zero;
            try
            {
                typeRef = CFStringCreateWithCString(IntPtr.Zero, assertionType, CfStringEncodingUtf8);
                reasonRef = CFStringCreateWithCString(IntPtr.Zero, reason, CfStringEncodingUtf8);
                if (typeRef == IntPtr.Zero || reasonRef == IntPtr.Zero)
                {
                    return false;
                }

                return IOPMAssertionCreateWithName(typeRef, IoPmAssertionLevelOn, reasonRef, out assertionId) == IoReturnSuccess;
            }
            catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException)
            {
                assertionId = 0;
                return false;
            }
            finally
            {
                if (reasonRef != IntPtr.Zero)
                {
                    CFRelease(reasonRef);
                }
                if (typeRef != IntPtr.Zero)
                {
                    CFRelease(typeRef);
                }
            }
        }

        public bool Release(uint assertionId)
        {
            if (!IsAvailable)
            {
                return false;
            }

            try
            {
                return IOPMAssertionRelease(assertionId) == IoReturnSuccess;
            }
            catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException)
            {
                return false;
            }
        }

        [SuppressMessage("Globalization", "CA2101", Justification = "CoreFoundation C API taking UTF-8; marshalled explicitly as LPUTF8Str.")]
        [DllImport(CoreFoundationFramework, EntryPoint = "CFStringCreateWithCString")]
        private static extern IntPtr CFStringCreateWithCString(
            IntPtr allocator,
            [MarshalAs(UnmanagedType.LPUTF8Str)] string cStr,
            uint encoding);

        [DllImport(CoreFoundationFramework, EntryPoint = "CFRelease")]
        private static extern void CFRelease(IntPtr cf);

        [DllImport(IoKitFramework, EntryPoint = "IOPMAssertionCreateWithName")]
        private static extern int IOPMAssertionCreateWithName(
            IntPtr assertionType,
            uint assertionLevel,
            IntPtr assertionName,
            out uint assertionId);

        [DllImport(IoKitFramework, EntryPoint = "IOPMAssertionRelease")]
        private static extern int IOPMAssertionRelease(uint assertionId);
    }
}
