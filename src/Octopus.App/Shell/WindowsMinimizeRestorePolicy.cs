using System.Runtime.InteropServices;
using AwAUI.Platform;
using AwAUI.UI;

namespace Octopus.App.Shell;

/// <summary>
/// Cross-platform testable Win32 minimize/restore and DWM-cloak decision policy preserving fixes
/// #265 (taskbar restore / SC_RESTORE), #291 (maximized DWM-cloaked restore without un-maximizing),
/// and #380 (multi-monitor Show Desktop WM_ACTIVATE / WM_SHOWWINDOW state reconciliation).
/// 1:1 AwAUI counterpart of <c>MinimizedTaskbarRestorePolicy</c> &amp; <c>WindowsMinimizeRestoreGuard</c>.
/// </summary>
public static class WindowsMinimizeRestorePolicy
{
    public const uint WmActivate = 0x0006;
    public const uint WmSize = 0x0005;
    public const uint WmShowWindow = 0x0018;
    public const uint WmSysCommand = 0x0112;
    public const uint WmInitMenu = 0x0116;
    public const uint WmInitMenuPopup = 0x0117;

    public const uint WaActive = 1;
    public const uint WaClickActive = 2;

    public const int SizeRestored = 0;
    public const int SizeMinimized = 1;
    public const int SizeMaximized = 2;

    public const uint ScSize = 0xF000;
    public const uint ScMove = 0xF010;
    public const uint ScMinimize = 0xF020;
    public const uint ScMaximize = 0xF030;
    public const uint ScRestore = 0xF120;

    public const int SwShowMaximized = 3;
    public const int SwShow = 5;
    public const int SwRestore = 9;

    public enum Action
    {
        None,
        /// <summary>Ensure SC_RESTORE is enabled on the system menu and let DefWindowProc continue.</summary>
        RepairSystemMenuPassThrough,
        /// <summary>Ensure SC_RESTORE is enabled and swallow the message so the host does not disable it.</summary>
        RepairSystemMenuAndHandle,
        /// <summary>Ensure SC_RESTORE is enabled and restore the iconic window directly via ShowWindow(SW_RESTORE).</summary>
        RestoreIconicWindowAndHandle,
        /// <summary>Let the host handle a completed restore, and reconcile WindowState if it is still <c>Minimized</c>.</summary>
        SyncMinimizedStatePassThrough,
    }

    public static Action Decide(uint msg, nint wParam, bool isIconic)
    {
        switch (msg)
        {
            case WmInitMenu when isIconic:
                return Action.RepairSystemMenuAndHandle;

            case WmInitMenuPopup when isIconic:
                return Action.RepairSystemMenuPassThrough;

            case WmSize when (int)wParam == SizeMinimized:
                return Action.RepairSystemMenuPassThrough;

            // Shell-driven restore (taskbar click) arrives as WM_SIZE(SIZE_RESTORED / SIZE_MAXIMIZED)
            // once the native window is no longer iconic.
            case WmSize when !isIconic && (int)wParam is SizeRestored or SizeMaximized:
                return Action.SyncMinimizedStatePassThrough;

            // Backstop for Windows builds delivering WM_SHOWWINDOW(TRUE) on taskbar restore.
            case WmShowWindow when !isIconic && wParam != 0:
                return Action.SyncMinimizedStatePassThrough;

            // Multi-monitor taskbar / Show Desktop restores activate without always sending WM_SIZE/WM_SHOWWINDOW.
            case WmActivate when !isIconic && (uint)(wParam & 0xFFFF) is WaActive or WaClickActive
                && (((nuint)wParam >> 16) & 0xFFFF) == 0:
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
    public static bool RepairsSystemMenu(Action action) =>
        action is Action.RepairSystemMenuPassThrough
            or Action.RepairSystemMenuAndHandle
            or Action.RestoreIconicWindowAndHandle;

    /// <summary>Maps the native Win32 zoomed state to the matching restored AwAUI <see cref="WindowState"/>.</summary>
    public static WindowState ResolveRestoredWindowState(bool isZoomed) =>
        isZoomed ? WindowState.Maximized : WindowState.Normal;

    /// <summary>
    /// Picks the Win32 <c>ShowWindow</c> command needed to un-minimize or un-cloak a window without un-maximizing a
    /// maximized window that is only DWM-cloaked (for example after Show Desktop or on another virtual desktop).
    /// </summary>
    public static int? ResolveNativeShowCommand(bool isIconic, bool isCloaked, bool isZoomed) =>
        isIconic ? SwRestore
        : isCloaked ? (isZoomed ? SwShowMaximized : SwShow)
        : null;
}

/// <summary>
/// Applies <see cref="WindowsMinimizeRestorePolicy"/> to an AwAUI <see cref="Window"/>, restoring minimized or
/// DWM-cloaked windows cleanly on Windows while gracefully falling back to managed activation on macOS/Linux/headless.
/// </summary>
public static partial class WindowsMinimizeRestoreGuard
{
    private const uint MfByCommand = 0x0000;
    private const uint MfEnabled = 0x0000;
    private const uint MfGrayed = 0x0001;
    private const int DwmwaCloaked = 14;

    public static void EnsureRestoredAndForeground(Window window)
    {
        ArgumentNullException.ThrowIfNull(window);

        var hWnd = OperatingSystem.IsWindows() ? window.TryGetPlatformHandle()?.Handle ?? IntPtr.Zero : IntPtr.Zero;
        if (hWnd == IntPtr.Zero)
        {
            if (window.WindowState == WindowState.Minimized)
            {
                window.WindowState = WindowState.Normal;
            }

            if (!window.IsVisible && !window.IsClosed)
            {
                window.Show();
            }

            window.Activate();
            window.BringToFront();
            return;
        }

        var isIconic = IsIconic(hWnd) != 0;
        var isCloaked = !isIconic && IsCloaked(hWnd);
        var isZoomed = isCloaked && IsZoomed(hWnd) != 0;

        if (isIconic)
        {
            ApplyMinimizedSystemMenu(hWnd, window.Resizable);
        }

        if (WindowsMinimizeRestorePolicy.ResolveNativeShowCommand(isIconic, isCloaked, isZoomed) is { } showCommand)
        {
            _ = ShowWindow(hWnd, showCommand);
        }

        _ = SetForegroundWindow(hWnd);

        if (window.IsVisible && window.WindowState != WindowState.FullScreen && IsIconic(hWnd) == 0 && !IsCloaked(hWnd))
        {
            var target = WindowsMinimizeRestorePolicy.ResolveRestoredWindowState(IsZoomed(hWnd) != 0);
            if (window.WindowState != target)
            {
                window.WindowState = target;
            }
        }
    }

    public static void ApplyMinimizedSystemMenu(IntPtr hWnd, bool canMaximize)
    {
        if (!OperatingSystem.IsWindows() || hWnd == IntPtr.Zero)
        {
            return;
        }

        var menu = GetSystemMenu(hWnd, false);
        if (menu == IntPtr.Zero)
        {
            return;
        }

        _ = EnableMenuItem(menu, WindowsMinimizeRestorePolicy.ScRestore, MfByCommand | MfEnabled);
        _ = EnableMenuItem(menu, WindowsMinimizeRestorePolicy.ScMove, MfByCommand | MfGrayed);
        _ = EnableMenuItem(menu, WindowsMinimizeRestorePolicy.ScSize, MfByCommand | MfGrayed);
        _ = EnableMenuItem(menu, WindowsMinimizeRestorePolicy.ScMinimize, MfByCommand | MfGrayed);
        _ = EnableMenuItem(menu, WindowsMinimizeRestorePolicy.ScMaximize, MfByCommand | (canMaximize ? MfEnabled : MfGrayed));
        _ = SetMenuDefaultItem(menu, WindowsMinimizeRestorePolicy.ScRestore, 0);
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

    [LibraryImport("dwmapi.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial int DwmGetWindowAttribute(IntPtr hWnd, int dwAttribute, out int pvAttribute, int cbAttribute);

    private static bool IsCloaked(IntPtr hWnd) =>
        DwmGetWindowAttribute(hWnd, DwmwaCloaked, out var cloaked, sizeof(int)) == 0 && cloaked != 0;
}
