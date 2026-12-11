using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Octopus.App.Shell;
using Xunit;

namespace Octopus.App.Tests;

public sealed class WindowsMinimizeRestoreGuardTests
{
    [Fact]
    public void Issue265_InitMenu_while_iconic_repairs_system_menu_and_swallows_avalonia_override()
    {
        var action = MinimizedTaskbarRestorePolicy.Decide(
            MinimizedTaskbarRestorePolicy.WmInitMenu,
            wParam: 0,
            isIconic: true);

        Assert.Equal(MinimizedTaskbarRestorePolicy.Action.RepairSystemMenuAndHandle, action);
    }

    [Fact]
    public void Issue265_InitMenu_while_not_iconic_passes_through()
    {
        var action = MinimizedTaskbarRestorePolicy.Decide(
            MinimizedTaskbarRestorePolicy.WmInitMenu,
            wParam: 0,
            isIconic: false);

        Assert.Equal(MinimizedTaskbarRestorePolicy.Action.None, action);
    }

    [Fact]
    public void Issue265_SizeMinimized_repairs_system_menu_without_swallowing_wm_size()
    {
        var action = MinimizedTaskbarRestorePolicy.Decide(
            MinimizedTaskbarRestorePolicy.WmSize,
            wParam: MinimizedTaskbarRestorePolicy.SizeMinimized,
            isIconic: true);

        Assert.Equal(MinimizedTaskbarRestorePolicy.Action.RepairSystemMenuPassThrough, action);
    }

    [Fact]
    public void Issue265_SysCommand_Restore_while_iconic_restores_window_directly()
    {
        // Win32 puts extra flags in the low 4 bits of SC_*; mask 0xFFF0 must still match SC_RESTORE.
        var action = MinimizedTaskbarRestorePolicy.Decide(
            MinimizedTaskbarRestorePolicy.WmSysCommand,
            wParam: (nint)(MinimizedTaskbarRestorePolicy.ScRestore | 0x0002),
            isIconic: true);

        Assert.Equal(MinimizedTaskbarRestorePolicy.Action.RestoreIconicWindowAndHandle, action);
    }

    [Fact]
    public void Issue291_SizeRestored_after_native_restore_syncs_state_without_touching_system_menu()
    {
        var action = MinimizedTaskbarRestorePolicy.Decide(
            MinimizedTaskbarRestorePolicy.WmSize,
            wParam: MinimizedTaskbarRestorePolicy.SizeRestored,
            isIconic: false);

        Assert.Equal(MinimizedTaskbarRestorePolicy.Action.SyncMinimizedStatePassThrough, action);
        Assert.False(MinimizedTaskbarRestorePolicy.RepairsSystemMenu(action));
    }

    [Fact]
    public void Issue291_SizeMaximized_after_native_restore_syncs_state_without_touching_system_menu()
    {
        var action = MinimizedTaskbarRestorePolicy.Decide(
            MinimizedTaskbarRestorePolicy.WmSize,
            wParam: MinimizedTaskbarRestorePolicy.SizeMaximized,
            isIconic: false);

        Assert.Equal(MinimizedTaskbarRestorePolicy.Action.SyncMinimizedStatePassThrough, action);
        Assert.False(MinimizedTaskbarRestorePolicy.RepairsSystemMenu(action));
    }

    [Fact]
    public void Issue291_ShowWindow_visible_after_native_restore_syncs_state_and_hidden_is_ignored()
    {
        var shown = MinimizedTaskbarRestorePolicy.Decide(
            MinimizedTaskbarRestorePolicy.WmShowWindow,
            wParam: 1,
            isIconic: false);
        Assert.Equal(MinimizedTaskbarRestorePolicy.Action.SyncMinimizedStatePassThrough, shown);
        Assert.False(MinimizedTaskbarRestorePolicy.RepairsSystemMenu(shown));

        var hidden = MinimizedTaskbarRestorePolicy.Decide(
            MinimizedTaskbarRestorePolicy.WmShowWindow,
            wParam: 0,
            isIconic: false);
        Assert.Equal(MinimizedTaskbarRestorePolicy.Action.None, hidden);
    }

    [Fact]
    public void Issue291_SizeRestored_while_still_iconic_returns_none()
    {
        var action = MinimizedTaskbarRestorePolicy.Decide(
            MinimizedTaskbarRestorePolicy.WmSize,
            wParam: MinimizedTaskbarRestorePolicy.SizeRestored,
            isIconic: true);

        Assert.Equal(MinimizedTaskbarRestorePolicy.Action.None, action);
    }

    [Fact]
    public void Issue291_Only_iconic_actions_repair_system_menu_and_zoomed_state_preserves_maximized()
    {
        Assert.False(MinimizedTaskbarRestorePolicy.RepairsSystemMenu(MinimizedTaskbarRestorePolicy.Action.None));
        Assert.False(MinimizedTaskbarRestorePolicy.RepairsSystemMenu(MinimizedTaskbarRestorePolicy.Action.SyncMinimizedStatePassThrough));
        Assert.True(MinimizedTaskbarRestorePolicy.RepairsSystemMenu(MinimizedTaskbarRestorePolicy.Action.RepairSystemMenuPassThrough));
        Assert.True(MinimizedTaskbarRestorePolicy.RepairsSystemMenu(MinimizedTaskbarRestorePolicy.Action.RepairSystemMenuAndHandle));
        Assert.True(MinimizedTaskbarRestorePolicy.RepairsSystemMenu(MinimizedTaskbarRestorePolicy.Action.RestoreIconicWindowAndHandle));

        Assert.Equal(WindowState.Normal, MinimizedTaskbarRestorePolicy.ResolveRestoredWindowState(isZoomed: false));
        Assert.Equal(WindowState.Maximized, MinimizedTaskbarRestorePolicy.ResolveRestoredWindowState(isZoomed: true));
    }

    [AvaloniaFact]
    public void Issue265_Guard_attaches_cleanly_to_window()
    {
        var window = new Window { Width = 320, Height = 200 };
        WindowsMinimizeRestoreGuard.Attach(window);
        window.Show();
        window.Close();
    }
}
