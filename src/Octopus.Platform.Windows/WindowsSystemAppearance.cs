using System.Runtime.InteropServices;

namespace Octopus.Platform.Windows;

/// <summary>
/// Detects Windows dark mode from <c>HKCU\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize\AppsUseLightTheme</c>
/// (<c>0</c> = dark) using Win32 <c>advapi32.dll</c> P/Invoke (NativeAOT-safe, zero reflection) and polls periodically
/// to notify listeners when the user switches Windows light/dark theme.
/// </summary>
public sealed class WindowsSystemAppearance : ISystemAppearance
{
    private const string PersonalizeSubKey = @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize";
    private const string AppsUseLightThemeValue = "AppsUseLightTheme";
    private static readonly IntPtr HKeyCurrentUser = new(unchecked((int)0x80000001));
    private const uint KeyQueryValue = 0x0001;
    private const uint RegDword = 4;
    private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(3);

    private readonly Timer? _pollTimer;
    private volatile bool _prefersDark;
    private int _disposed;

    public WindowsSystemAppearance()
    {
        _prefersDark = QueryPrefersDark();
        if (OperatingSystem.IsWindows())
        {
            _pollTimer = new Timer(PollTick, null, PollInterval, PollInterval);
        }
    }

    public bool PrefersDark => _prefersDark;

    public event Action<bool>? PrefersDarkChanged;

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0)
        {
            _pollTimer?.Dispose();
        }
    }

    private void PollTick(object? state)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        var next = QueryPrefersDark();
        if (next == _prefersDark)
        {
            return;
        }

        _prefersDark = next;
        PrefersDarkChanged?.Invoke(next);
    }

    internal static bool QueryPrefersDark()
    {
        if (!OperatingSystem.IsWindows())
        {
            return false;
        }

        try
        {
            if (RegOpenKeyExW(HKeyCurrentUser, PersonalizeSubKey, 0, KeyQueryValue, out var hKey) != 0 || hKey == IntPtr.Zero)
            {
                return false;
            }

            try
            {
                uint dataType = 0;
                uint data = 1;
                uint dataSize = sizeof(uint);
                var status = RegQueryValueExW(hKey, AppsUseLightThemeValue, IntPtr.Zero, ref dataType, ref data, ref dataSize);
                if (status == 0 && dataType == RegDword)
                {
                    return data == 0;
                }

                return false;
            }
            finally
            {
                _ = RegCloseKey(hKey);
            }
        }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException)
        {
            return false;
        }
    }

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int RegOpenKeyExW(
        IntPtr hKey,
        string lpSubKey,
        uint ulOptions,
        uint samDesired,
        out IntPtr phkResult);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int RegQueryValueExW(
        IntPtr hKey,
        string lpValueName,
        IntPtr lpReserved,
        ref uint lpType,
        ref uint lpData,
        ref uint lpcbData);

    [DllImport("advapi32.dll", ExactSpelling = true)]
    private static extern int RegCloseKey(IntPtr hKey);
}
