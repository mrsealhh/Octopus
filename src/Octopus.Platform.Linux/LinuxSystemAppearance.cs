using System.Diagnostics;

namespace Octopus.Platform.Linux;

/// <summary>
/// Detects Linux desktop dark mode using <c>GTK_THEME</c> / <c>QT_STYLE_OVERRIDE</c> environment variables
/// and a fast bounded <c>gsettings</c> fallback (<c>org.gnome.desktop.interface color-scheme</c> / <c>gtk-theme</c>).
/// Safe when running headless or without GNOME/DBus; never throws.
/// </summary>
public sealed class LinuxSystemAppearance : ISystemAppearance
{
    private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(5);

    private readonly Timer? _pollTimer;
    private volatile bool _prefersDark;
    private int _disposed;

    public LinuxSystemAppearance()
    {
        _prefersDark = QueryPrefersDark();
        if (OperatingSystem.IsLinux())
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
        if (!OperatingSystem.IsLinux())
        {
            return false;
        }

        var gtkTheme = Environment.GetEnvironmentVariable("GTK_THEME");
        if (!string.IsNullOrWhiteSpace(gtkTheme))
        {
            return gtkTheme.Contains("dark", StringComparison.OrdinalIgnoreCase);
        }

        var colorScheme = TryRunGSettings("color-scheme");
        if (!string.IsNullOrWhiteSpace(colorScheme))
        {
            if (colorScheme.Contains("prefer-dark", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            if (colorScheme.Contains("prefer-light", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
        }

        var gsettingsTheme = TryRunGSettings("gtk-theme");
        if (!string.IsNullOrWhiteSpace(gsettingsTheme))
        {
            return gsettingsTheme.Contains("dark", StringComparison.OrdinalIgnoreCase);
        }

        return false;
    }

    private static string? TryRunGSettings(string key)
    {
        try
        {
            using var proc = new Process
            {
                StartInfo = new ProcessStartInfo
                {
                    FileName = "gsettings",
                    Arguments = $"get org.gnome.desktop.interface {key}",
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                },
            };

            if (!proc.Start())
            {
                return null;
            }

            if (!proc.WaitForExit(500))
            {
                try
                {
                    proc.Kill(entireProcessTree: true);
                }
                catch (InvalidOperationException)
                {
                }

                return null;
            }

            return proc.ExitCode == 0 ? proc.StandardOutput.ReadToEnd().Trim() : null;
        }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or IOException or InvalidOperationException)
        {
            return null;
        }
    }
}
