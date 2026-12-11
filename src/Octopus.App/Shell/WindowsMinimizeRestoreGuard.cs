using System.Runtime.InteropServices;
using Avalonia.Controls;
using Avalonia.Threading;

namespace Octopus.App.Shell;

/// <summary>
/// Decision helper for <see cref="WindowsMinimizeRestoreGuard"/> so the Win32 message rules can be unit-tested on all platforms.
/// </summary>
internal static class MinimizedTaskbarRestorePolicy
{
    internal const uint WmSize = 0x0005;
    internal const uint WmShowWindow = 0x0018;
    internal const uint WmSysCommand = 0x0112;
    internal const uint WmInitMenu = 0x0116;
    internal const uint WmInitMenuPopup = 0x0117;

    internal const int SizeRestored = 0;
    internal const int SizeMinimized = 1;
    internal const int SizeMaximized = 2;

    internal const uint ScSize = 0xF000;
    internal const uint ScMove = 0xF010;
    internal const uint ScMinimize = 0xF020;
    internal const uint ScMaximize = 0xF030;
    internal const uint ScRestore = 0xF120;

    internal enum Action
    {
        None,
        /// <summary>Ensure SC_RESTORE is enabled on the system menu and let Avalonia/DefWindowProc continue.</summary>
        RepairSystemMenuPassThrough,
        /// <summary>Ensure SC_RESTORE is enabled and swallow the message so Avalonia's broken UpdateSystemMenu does not disable it.</summary>
        RepairSystemMenuAndHandle,
        /// <summary>Ensure SC_RESTORE is enabled and restore the iconic window directly via ShowWindow(SW_RESTORE).</summary>
        RestoreIconicWindowAndHandle,
        /// <summary>Let Avalonia handle a completed restore, and reconcile WindowState if it is still <c>Minimized</c>.</summary>
        SyncMinimizedStatePassThrough,
    }

    internal static Action Decide(uint msg, nint wParam, bool isIconic)
    {
        switch (msg)
        {
            case WmInitMenu when isIconic:
                return Action.RepairSystemMenuAndHandle;

            case WmInitMenuPopup when isIconic:
                return Action.RepairSystemMenuPassThrough;

            case WmSize when (int)wParam == SizeMinimized:
                return Action.RepairSystemMenuPassThrough;

            // A shell-driven restore (taskbar click) arrives as WM_SIZE(SIZE_RESTORED / SIZE_MAXIMIZED) once the
            // native window is no longer iconic. Ordinary resizes hit this case too, so the guard checks
            // window.WindowState == Minimized before posting.
            case WmSize when !isIconic && (int)wParam is SizeRestored or SizeMaximized:
                return Action.SyncMinimizedStatePassThrough;

            // Backstop for Windows builds where restoring from the taskbar delivers WM_SHOWWINDOW(TRUE) reliably.
            case WmShowWindow when !isIconic && wParam != 0:
                return Action.SyncMinimizedStatePassThrough;

            case WmSysCommand when isIconic && ((uint)(wParam & 0xFFF0)) == ScRestore:
                return Action.RestoreIconicWindowAndHandle;

            default:
                return Action.None;
        }
    }

    /// <summary>
    /// Only decisions made while the window is iconic may rewrite the system menu; rewriting it after an ordinary
    /// resize or completed restore would leave Move/Size/Minimize disabled on a normal window.
    /// </summary>
    internal static bool RepairsSystemMenu(Action action) =>
        action is Action.RepairSystemMenuPassThrough
            or Action.RepairSystemMenuAndHandle
            or Action.RestoreIconicWindowAndHandle;

    /// <summary>Maps the native Win32 zoomed state to the matching restored Avalonia <see cref="WindowState"/>.</summary>
    internal static WindowState ResolveRestoredWindowState(bool isZoomed) =>
        isZoomed ? WindowState.Maximized : WindowState.Normal;
}

/// <summary>
/// Works around an Avalonia 12.2.x Win32 bug where <c>WindowImpl.WindowState</c> compares
/// <c>WINDOWPLACEMENT.showCmd</c> against <c>SW_MINIMIZE</c> (6) instead of <c>SW_SHOWMINIMIZED</c> (2), causing
/// <c>UpdateSystemMenu</c> on <c>WM_INITMENU</c> to misread a minimized window as <c>Normal</c> and disable
/// <c>SC_RESTORE</c>. On Windows 10, that breaks restoring the minimized window from the taskbar button (#265).
/// </summary>
internal static partial class WindowsMinimizeRestoreGuard
{
    private const uint MfByCommand = 0x0000;
    private const uint MfEnabled = 0x0000;
    private const uint MfGrayed = 0x0001;
    private const int SwRestore = 9;

    public static void Attach(Window window)
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        IntPtr OnWndProc(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam, ref bool handled)
        {
            var iconic = IsIconic(hWnd) != 0;
            var action = MinimizedTaskbarRestorePolicy.Decide(msg, wParam, iconic);
            if (action == MinimizedTaskbarRestorePolicy.Action.None)
            {
                return IntPtr.Zero;
            }

            if (msg == MinimizedTaskbarRestorePolicy.WmInitMenuPopup)
            {
                var sysMenu = GetSystemMenu(hWnd, false);
                if (sysMenu == IntPtr.Zero || wParam != sysMenu)
                {
                    return IntPtr.Zero;
                }
            }

            if (action == MinimizedTaskbarRestorePolicy.Action.SyncMinimizedStatePassThrough)
            {
                // OnWndProc runs on the UI thread; guard here so ordinary window resizing never allocates or posts.
                if (window.WindowState == WindowState.Minimized)
                {
                    SyncManagedRestore(window, hWnd);
                }
                return IntPtr.Zero;
            }

            if (MinimizedTaskbarRestorePolicy.RepairsSystemMenu(action))
            {
                var canMaximize = window.CanResize && window.CanMaximize;
                ApplyMinimizedSystemMenu(hWnd, canMaximize);
            }

            if (action == MinimizedTaskbarRestorePolicy.Action.RepairSystemMenuAndHandle)
            {
                handled = true;
                return IntPtr.Zero;
            }

            if (action == MinimizedTaskbarRestorePolicy.Action.RestoreIconicWindowAndHandle)
            {
                _ = ShowWindow(hWnd, SwRestore);
                _ = SetForegroundWindow(hWnd);
                SyncManagedRestore(window, hWnd);
                handled = true;
                return IntPtr.Zero;
            }

            return IntPtr.Zero;
        }

        var callback = new Win32Properties.CustomWndProcHookCallback(OnWndProc);
        Win32Properties.AddWndProcHookCallback(window, callback);
        window.Closed += (_, _) => Win32Properties.RemoveWndProcHookCallback(window, callback);
    }

    /// <summary>
    /// Ensures a native Win32 window is restored if minimized (even when Avalonia 12.2.x misreads its state as Normal)
    /// and requests foreground activation. No-op on non-Windows platforms.
    /// </summary>
    public static void EnsureRestoredAndForeground(Window window)
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }
        var hWnd = window.TryGetPlatformHandle()?.Handle ?? IntPtr.Zero;
        if (hWnd == IntPtr.Zero)
        {
            return;
        }
        if (IsIconic(hWnd) != 0)
        {
            _ = ShowWindow(hWnd, SwRestore);
        }
        _ = SetForegroundWindow(hWnd);
        if (window.WindowState == WindowState.Minimized)
        {
            SyncManagedRestore(window, hWnd);
        }
    }

    /// <summary>
    /// Reconciles Avalonia's managed <see cref="Window.WindowState"/> after a native Win32 restore so the window
    /// leaves its minimized render/spin state on the first taskbar click (#291), preserving Maximized when zoomed.
    /// </summary>
    private static void SyncManagedRestore(Window window, IntPtr hWnd) =>
        Dispatcher.UIThread.Post(
            () =>
            {
                if (window.WindowState != WindowState.Minimized || IsIconic(hWnd) != 0)
                {
                    return;
                }
                window.WindowState = MinimizedTaskbarRestorePolicy.ResolveRestoredWindowState(IsZoomed(hWnd) != 0);
                window.Activate();
            },
            DispatcherPriority.Send);

    private static void ApplyMinimizedSystemMenu(IntPtr hWnd, bool canMaximize)
    {
        var menu = GetSystemMenu(hWnd, false);
        if (menu == IntPtr.Zero) return;

        _ = EnableMenuItem(menu, MinimizedTaskbarRestorePolicy.ScRestore, MfByCommand | MfEnabled);
        _ = EnableMenuItem(menu, MinimizedTaskbarRestorePolicy.ScMove, MfByCommand | MfGrayed);
        _ = EnableMenuItem(menu, MinimizedTaskbarRestorePolicy.ScSize, MfByCommand | MfGrayed);
        _ = EnableMenuItem(menu, MinimizedTaskbarRestorePolicy.ScMinimize, MfByCommand | MfGrayed);
        _ = EnableMenuItem(menu, MinimizedTaskbarRestorePolicy.ScMaximize, MfByCommand | (canMaximize ? MfEnabled : MfGrayed));
        _ = SetMenuDefaultItem(menu, MinimizedTaskbarRestorePolicy.ScRestore, 0);
    }

    [LibraryImport("user32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial int IsIconic(IntPtr hWnd);

    [LibraryImport("user32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial int IsZoomed(IntPtr hWnd);

    [LibraryImport("user32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial IntPtr GetSystemMenu(IntPtr hWnd, [MarshalAs(UnmanagedType.Bool)] bool bRevert);

    [LibraryImport("user32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial int EnableMenuItem(IntPtr hMenu, uint uIDEnableItem, uint uEnable);

    [LibraryImport("user32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetMenuDefaultItem(IntPtr hMenu, uint uItem, uint fByPos);

    [LibraryImport("user32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool ShowWindow(IntPtr hWnd, int nCmdShow);

    [LibraryImport("user32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetForegroundWindow(IntPtr hWnd);
}
