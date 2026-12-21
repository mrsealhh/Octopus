
namespace Octopus.App.Files;

/// <summary>Supported file preview and editor dispatch kinds for <see cref="AwFileTabView"/>.</summary>
public enum AwFileKind
{
    Code,
    Markdown,
    Image,
    Svg,
    Video,
    Audio,
}

/// <summary>Detects <see cref="AwFileKind"/> and editor language ids from paths and file extensions.</summary>
public static class AwFileKinds
{
    private static readonly HashSet<string> MarkdownExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".md", ".markdown", ".mdx", ".mkd",
    };

    private static readonly HashSet<string> RasterImageExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".png", ".apng", ".jpg", ".jpeg", ".jpe", ".jfif", ".gif", ".webp", ".bmp", ".ico",
    };

    private static readonly HashSet<string> VideoExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".mp4", ".m4v", ".mov", ".webm", ".mkv", ".avi", ".ogv", ".mpeg", ".mpg", ".3gp", ".wmv",
    };

    private static readonly HashSet<string> AudioExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".mp3", ".wav", ".ogg", ".flac", ".m4a", ".aac", ".opus", ".oga",
    };

    private static readonly HashSet<string> HtmlExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".html", ".htm", ".xhtml",
    };

    private static readonly Dictionary<string, string> ExtensionLanguages = new(StringComparer.OrdinalIgnoreCase)
    {
        [".cs"] = "csharp",
        [".csx"] = "csharp",
        [".fs"] = "fsharp",
        [".fsx"] = "fsharp",
        [".vb"] = "vb",
        [".ts"] = "typescript",
        [".tsx"] = "typescript",
        [".mts"] = "typescript",
        [".cts"] = "typescript",
        [".js"] = "javascript",
        [".jsx"] = "javascript",
        [".mjs"] = "javascript",
        [".cjs"] = "javascript",
        [".json"] = "json",
        [".jsonc"] = "json",
        [".yml"] = "yaml",
        [".yaml"] = "yaml",
        [".toml"] = "toml",
        [".xml"] = "xml",
        [".axaml"] = "xml",
        [".xaml"] = "xml",
        [".csproj"] = "xml",
        [".props"] = "xml",
        [".targets"] = "xml",
        [".slnx"] = "xml",
        [".xlf"] = "xml",
        [".svg"] = "xml",
        [".html"] = "html",
        [".htm"] = "html",
        [".awaui"] = "html",
        [".css"] = "css",
        [".scss"] = "scss",
        [".less"] = "less",
        [".md"] = "markdown",
        [".markdown"] = "markdown",
        [".py"] = "python",
        [".rs"] = "rust",
        [".go"] = "go",
        [".java"] = "java",
        [".kt"] = "kotlin",
        [".kts"] = "kotlin",
        [".swift"] = "swift",
        [".c"] = "c",
        [".h"] = "c",
        [".cc"] = "cpp",
        [".cpp"] = "cpp",
        [".cxx"] = "cpp",
        [".hpp"] = "cpp",
        [".sh"] = "shell",
        [".bash"] = "shell",
        [".zsh"] = "shell",
        [".ps1"] = "powershell",
        [".sql"] = "sql",
        [".graphql"] = "graphql",
        [".gql"] = "graphql",
        [".dockerfile"] = "dockerfile",
        [".rb"] = "ruby",
        [".php"] = "php",
        [".lua"] = "lua",
        [".r"] = "r",
        [".dart"] = "dart",
        [".zig"] = "zig",
        [".ini"] = "ini",
        [".conf"] = "ini",
        [".diff"] = "diff",
        [".patch"] = "diff",
    };

    public static AwFileKind Detect(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return AwFileKind.Code;
        }

        var ext = Path.GetExtension(path);
        if (string.Equals(ext, ".svg", StringComparison.OrdinalIgnoreCase))
        {
            return AwFileKind.Svg;
        }

        if (MarkdownExtensions.Contains(ext))
        {
            return AwFileKind.Markdown;
        }

        if (RasterImageExtensions.Contains(ext))
        {
            return AwFileKind.Image;
        }

        if (VideoExtensions.Contains(ext))
        {
            return AwFileKind.Video;
        }

        if (AudioExtensions.Contains(ext))
        {
            return AwFileKind.Audio;
        }

        return AwFileKind.Code;
    }

    public static bool IsHtmlFile(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return false;
        }

        return HtmlExtensions.Contains(Path.GetExtension(path));
    }

    public static string LanguageIdFor(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return "plaintext";
        }

        var fileName = Path.GetFileName(path);
        if (string.Equals(fileName, "Dockerfile", StringComparison.OrdinalIgnoreCase))
        {
            return "dockerfile";
        }

        if (string.Equals(fileName, "Makefile", StringComparison.OrdinalIgnoreCase))
        {
            return "makefile";
        }

        var ext = Path.GetExtension(path);
        return !string.IsNullOrEmpty(ext) && ExtensionLanguages.TryGetValue(ext, out var languageId)
            ? languageId
            : "plaintext";
    }
}
