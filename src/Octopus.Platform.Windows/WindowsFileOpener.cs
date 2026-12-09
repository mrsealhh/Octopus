using System.ComponentModel;
using System.Diagnostics;

namespace Octopus.Platform.Windows;

/// <summary>Explorer opens files with their default app; <c>/select,"path"</c> highlights an item.</summary>
public sealed class WindowsFileOpener : IFileOpener
{
    public void Open(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return;
        DetachedProcess.StartWithArguments("explorer.exe", BuildOpenArguments(path));
    }

    /// <summary>
    /// Hands the address to the shell, which opens it in the default browser. <c>explorer.exe &lt;url&gt;</c> is not
    /// used: given an address with a query (the sign-in page's <c>?code=</c>) it opens a File Explorer window instead.
    /// </summary>
    public bool OpenUrl(string url)
    {
        if (!WebUrl.IsHttp(url)) return false;
        try
        {
            using var process = Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
            return true;
        }
        catch (Win32Exception)
        {
            return false;
        }
    }

    public void Reveal(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return;
        DetachedProcess.StartWithArguments("explorer.exe", BuildRevealArguments(path));
    }

    internal static string NormalizeExplorerPath(string path)
    {
        var normalized = path.Trim().Replace("\"", string.Empty, StringComparison.Ordinal).Replace('/', '\\');
        if (normalized.Length == 0) return string.Empty;

        // Drive root ("C:", "C:\", "C:\\\") -> "C:\"
        if (normalized.Length >= 2 && char.IsAsciiLetter(normalized[0]) && normalized[1] == ':')
        {
            var rest = normalized[2..].TrimEnd('\\');
            return rest.Length == 0 ? $"{normalized[0]}:\\" : $"{normalized[0]}:{rest}";
        }

        // UNC paths keep leading "\\", strip trailing separators so explorer.exe does not fall back to Documents.
        if (normalized.StartsWith(@"\\", StringComparison.Ordinal))
        {
            var body = normalized[2..].TrimEnd('\\');
            return body.Length == 0 ? @"\\" : @"\\" + body;
        }

        return normalized.TrimEnd('\\');
    }

    internal static bool IsRootDirectoryPath(string normalizedPath)
    {
        if (normalizedPath.Length == 3
            && char.IsAsciiLetter(normalizedPath[0])
            && normalizedPath[1] == ':'
            && normalizedPath[2] == '\\')
        {
            return true;
        }

        if (normalizedPath.StartsWith(@"\\", StringComparison.Ordinal))
        {
            var parts = normalizedPath[2..].Split('\\', StringSplitOptions.RemoveEmptyEntries);
            return parts.Length <= 2;
        }

        return false;
    }

    internal static string BuildOpenArguments(string path)
    {
        var normalized = NormalizeExplorerPath(path);
        return $"\"{normalized}\"";
    }

    internal static string BuildRevealArguments(string path)
    {
        var normalized = NormalizeExplorerPath(path);
        // explorer.exe /select,C:\ cannot select a drive or share root and falls back to Documents; open it directly.
        return IsRootDirectoryPath(normalized)
            ? $"\"{normalized}\""
            : $"/select,\"{normalized}\"";
    }
}
