using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using Octopus.Mobile.Common;

namespace Octopus.Mobile.iOS;

/// <summary>
/// P/Invoke bridge into <c>libOctopusLiveActivityBridge.a</c> (compiled from Swift ActivityKit/WidgetKit
/// sources in <c>src/Octopus.Mobile.iOS/LiveActivity/</c>) and the App Group shared container
/// (<c>group.com.aidotnet.octopus.mobile</c>) for Dynamic Island Live Activities and iOS 18 Control Center.
/// </summary>
internal static class IosLiveActivityBridge
{
    public const string AppGroupId = "group.com.aidotnet.octopus.mobile";

    private static int s_callbackInstalled;

    public static string? LastPushToken { get; private set; }

    public static void InstallTokenCallback()
    {
        if (!OperatingSystem.IsIOSVersionAtLeast(16, 2) || Interlocked.Exchange(ref s_callbackInstalled, 1) != 0)
        {
            return;
        }

        try
        {
            unsafe
            {
                NativeMethods.SetTokenCallback(&OnNativeLiveActivityToken);
            }
        }
        catch (Exception ex) when (ex is EntryPointNotFoundException or DllNotFoundException)
        {
            Debug.WriteLine($"[iOS LIVE_STATUS] Live Activity token callback unavailable: {ex.Message}");
        }
    }

    public static bool IsSupported()
    {
        if (!OperatingSystem.IsIOSVersionAtLeast(16, 2)) return false;
        try
        {
            return NativeMethods.IsSupported() != 0;
        }
        catch (Exception ex) when (ex is EntryPointNotFoundException or DllNotFoundException)
        {
            return false;
        }
    }

    public static void Upsert(
        string stage,
        int runningCount,
        int pendingApprovalCount,
        int errorCount,
        string headline,
        string subtitle,
        string shortChipText,
        int progressPercent,
        bool isIndeterminate,
        DateTimeOffset startedAtUtc,
        string deepLinkUri = "octopus://activity")
    {
        if (!OperatingSystem.IsIOSVersionAtLeast(16, 2)) return;
        try
        {
            NativeMethods.Upsert(
                ToUtf8Z(stage),
                runningCount,
                pendingApprovalCount,
                errorCount,
                ToUtf8Z(headline),
                ToUtf8Z(subtitle),
                ToUtf8Z(shortChipText),
                progressPercent,
                isIndeterminate ? 1 : 0,
                startedAtUtc.ToUnixTimeMilliseconds() / 1000.0,
                ToUtf8Z(string.IsNullOrWhiteSpace(deepLinkUri) ? "octopus://activity" : deepLinkUri));
        }
        catch (Exception ex) when (ex is EntryPointNotFoundException or DllNotFoundException)
        {
            Debug.WriteLine($"[iOS LIVE_STATUS] Upsert failed: {ex.Message}");
        }
    }

    public static void Clear()
    {
        if (!OperatingSystem.IsIOSVersionAtLeast(16, 2)) return;
        try
        {
            NativeMethods.Clear();
        }
        catch (Exception ex) when (ex is EntryPointNotFoundException or DllNotFoundException)
        {
        }
    }

    public static string ResolveWidgetSnapshotDirectory(string fallbackDirectory)
    {
        try
        {
            var containerUrl = NSFileManager.DefaultManager.GetContainerUrl(AppGroupId);
            if (!string.IsNullOrWhiteSpace(containerUrl?.Path))
            {
                return containerUrl.Path;
            }
        }
        catch (Exception ex) when (ex is InvalidOperationException or NSErrorException)
        {
        }

        return fallbackDirectory;
    }

    public static void SyncControlCenterOverridesToPreferences()
    {
        try
        {
            if (NativeMethods.ConsumeMuteOverride(out var isMutedInt) == 0) return;

            var prefs = MobilePreferences.Current;
            if (isMutedInt != 0)
            {
                prefs.NotificationTier = MobileNotificationTier.Silent;
            }
            else
            {
                prefs.BackgroundNotificationsEnabled = true;
                if (prefs.NotificationTier == MobileNotificationTier.Silent)
                {
                    prefs.NotificationTier = MobileNotificationTier.All;
                }
            }
        }
        catch (Exception ex) when (ex is EntryPointNotFoundException or DllNotFoundException)
        {
        }
    }

    public static void SyncPreferencesMuteToControlCenter()
    {
        try
        {
            var prefs = MobilePreferences.Current;
            var isMuted = !prefs.BackgroundNotificationsEnabled || prefs.NotificationTier == MobileNotificationTier.Silent;
            NativeMethods.SyncMuteState(isMuted ? 1 : 0);
        }
        catch (Exception ex) when (ex is EntryPointNotFoundException or DllNotFoundException)
        {
        }
    }

    public static void ReloadWidgets()
    {
        try
        {
            NativeMethods.ReloadAll();
        }
        catch (Exception ex) when (ex is EntryPointNotFoundException or DllNotFoundException)
        {
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void OnNativeLiveActivityToken(IntPtr utf8Ptr)
    {
        if (utf8Ptr == IntPtr.Zero) return;
        var token = Marshal.PtrToStringUTF8(utf8Ptr);
        if (!string.IsNullOrWhiteSpace(token))
        {
            LastPushToken = token;
        }
    }

    private static byte[] ToUtf8Z(string value)
    {
        var count = Encoding.UTF8.GetByteCount(value);
        var bytes = new byte[count + 1];
        Encoding.UTF8.GetBytes(value, bytes);
        bytes[count] = 0;
        return bytes;
    }

    private static unsafe class NativeMethods
    {
        [DllImport("__Internal", EntryPoint = "octopus_live_activity_set_token_callback")]
        internal static extern void SetTokenCallback(delegate* unmanaged[Cdecl]<IntPtr, void> callback);

        [DllImport("__Internal", EntryPoint = "octopus_live_activity_is_supported")]
        internal static extern int IsSupported();

        [DllImport("__Internal", EntryPoint = "octopus_live_activity_upsert")]
        internal static extern void Upsert(
            byte[] stage,
            int runningCount,
            int pendingApprovalCount,
            int errorCount,
            byte[] headline,
            byte[] subtitle,
            byte[] shortChipText,
            int progressPercent,
            int isIndeterminate,
            double startedAtUnixSec,
            byte[] deepLinkUri);

        [DllImport("__Internal", EntryPoint = "octopus_live_activity_clear")]
        internal static extern void Clear();

        [DllImport("__Internal", EntryPoint = "octopus_widgets_reload_all")]
        internal static extern void ReloadAll();

        [DllImport("__Internal", EntryPoint = "octopus_widgets_sync_mute_state")]
        internal static extern void SyncMuteState(int isMuted);

        [DllImport("__Internal", EntryPoint = "octopus_widgets_consume_mute_override")]
        internal static extern int ConsumeMuteOverride(out int isMuted);
    }
}
