using System.ComponentModel;
using System.Diagnostics;

namespace Octopus.Platform;

/// <summary>Fire-and-forget launch of a helper such as open/xdg-open/explorer.</summary>
public static class DetachedProcess
{
    public static void Start(string fileName, params string[] arguments)
    {
        var startInfo = new ProcessStartInfo(fileName) { UseShellExecute = false, CreateNoWindow = true };
        foreach (var argument in arguments)
            startInfo.ArgumentList.Add(argument);
        try
        {
            // The opener exits on its own; disposing only releases our handle. A missing opener is not worth a crash.
            using var process = Process.Start(startInfo);
        }
        catch (Win32Exception) { }
    }

    /// <summary>
    /// Starts a process with a raw command-line argument string. Needed for Windows <c>explorer.exe /select,"..."</c>,
    /// which fails and falls back to the Documents folder if <c>ArgumentList</c> quotes the entire <c>/select,path</c>
    /// token as <c>"/select,path"</c>.
    /// </summary>
    public static void StartWithArguments(string fileName, string arguments)
    {
        var startInfo = new ProcessStartInfo(fileName, arguments) { UseShellExecute = false, CreateNoWindow = true };
        try
        {
            using var process = Process.Start(startInfo);
        }
        catch (Win32Exception) { }
    }
}
