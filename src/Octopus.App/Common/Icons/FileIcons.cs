using AwA.Arc;
using AwAUI.Svg;

namespace Octopus.App.Common.Icons;

/// <summary>Picks the colored file icon key (VS Code Material style) or fallback Lucide/Arc SVG for a file or folder.</summary>
public static class FileIcons
{
    public static string KeyFor(string name, bool isDirectory, bool isExpanded = false) =>
        FileIconStore.Instance.ResolveKey(name, isDirectory, isExpanded);

    public static SvgDocument For(string name, bool isDirectory, bool isExpanded = false)
    {
        if (isDirectory)
        {
            return isExpanded ? ArcIcons.FolderOpen : ArcIcons.Folder;
        }

        return Path.GetExtension(name).ToLowerInvariant() switch
        {
            ".cs" or ".csx" or ".fs" or ".vb" or ".c" or ".h" or ".cpp" or ".hpp" or ".cc" or ".java" or ".kt" or ".go" or ".rs"
                or ".py" or ".rb" or ".php" or ".swift" or ".js" or ".jsx" or ".ts" or ".tsx" or ".mjs" or ".cjs" or ".vue"
                or ".svelte" or ".html" or ".htm" or ".css" or ".scss" or ".less" or ".sql" or ".lua" or ".dart" or ".awaui" => ArcIcons.FileCode,
            ".sh" or ".bash" or ".zsh" or ".fish" or ".ps1" or ".bat" or ".cmd" => ArcIcons.Terminal,
            ".md" or ".markdown" or ".txt" or ".rst" or ".log" => ArcIcons.FileText,
            ".json" or ".jsonc" or ".json5" => ArcIcons.FileCode2,
            ".png" or ".jpg" or ".jpeg" or ".gif" or ".webp" or ".svg" or ".ico" or ".bmp" or ".icns" or ".avif" => ArcIcons.FileImage,
            ".mp3" or ".wav" or ".flac" or ".ogg" or ".m4a" => ArcIcons.Music,
            ".mp4" or ".mov" or ".mkv" or ".webm" or ".avi" => ArcIcons.FilePlay,
            ".zip" or ".tar" or ".gz" or ".tgz" or ".7z" or ".rar" or ".nupkg" => ArcIcons.FileArchive,
            ".csv" or ".tsv" or ".xlsx" or ".xls" => ArcIcons.FileSpreadsheet,
            ".yml" or ".yaml" or ".toml" or ".ini" or ".xml" or ".axaml" or ".xaml" or ".csproj" or ".props" or ".targets" or ".sln"
                or ".slnx" or ".xlf" or ".config" or ".env" or ".editorconfig" or ".gitignore" or ".gitattributes" => ArcIcons.Settings,
            ".lock" => ArcIcons.Lock,
            _ => ArcIcons.File,
        };
    }
}
