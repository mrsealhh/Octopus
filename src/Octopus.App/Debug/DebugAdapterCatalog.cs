using Octopus.App.Files.Lsp;

namespace Octopus.App.Debug;

/// <summary>One way to install a debug adapter on the user's machine.</summary>
public sealed record DebugAdapterInstallRecipe(
    string Tool,
    IReadOnlyList<string> Arguments,
    InstallPlatforms Platforms = InstallPlatforms.All,
    string? Description = null)
{
    public string CommandLine => Arguments.Count == 0 ? Tool : $"{Tool} {string.Join(' ', Arguments)}";

    public bool AppliesToCurrentPlatform =>
        (OperatingSystem.IsMacOS() && Platforms.HasFlag(InstallPlatforms.MacOS))
        || (OperatingSystem.IsLinux() && Platforms.HasFlag(InstallPlatforms.Linux))
        || (OperatingSystem.IsWindows() && Platforms.HasFlag(InstallPlatforms.Windows));
}

/// <summary>
/// Specification for a stdio Debug Adapter Protocol (DAP) executable.
/// Only true stdio DAP adapters belong here (never CDP/inspector endpoints like <c>node --inspect</c>).
/// </summary>
public sealed record DebugAdapterSpec(
    string Id,
    string DisplayName,
    string AdapterType,
    IReadOnlyList<string> LanguageIds,
    string Executable,
    IReadOnlyList<string> Arguments)
{
    /// <summary>Whether this adapter is enabled in the current release (true for P0 <c>netcoredbg</c>; false for P1 planned specs).</summary>
    public bool IsSupported { get; init; } = true;

    /// <summary>Upstream releases or documentation URL for manual installation.</summary>
    public string? ReleasesUrl { get; init; }

    /// <summary>Install recipes in order of preference.</summary>
    public IReadOnlyList<DebugAdapterInstallRecipe> Install { get; init; } = [];

    /// <summary>Human-readable manual install hints shown when no automated recipe matches.</summary>
    public IReadOnlyList<string> ManualHints { get; init; } = [];
}

/// <summary>Result of probing whether a debug adapter executable is installed on PATH.</summary>
public sealed record DetectedDebugAdapter(DebugAdapterSpec Spec, string? ExecutablePath)
{
    public bool IsInstalled => ExecutablePath is not null;

    public IReadOnlyList<DebugAdapterInstallRecipe> ApplicableRecipes =>
        Spec.Install.Where(r => r.AppliesToCurrentPlatform).ToList();

    public string FormatInstallHint()
    {
        var parts = new List<string>();
        foreach (var recipe in ApplicableRecipes)
        {
            parts.Add(recipe.CommandLine);
        }
        foreach (var hint in Spec.ManualHints)
        {
            if (!string.IsNullOrWhiteSpace(hint))
            {
                parts.Add(hint);
            }
        }
        if (parts.Count == 0 && !string.IsNullOrWhiteSpace(Spec.ReleasesUrl))
        {
            parts.Add(Spec.ReleasesUrl);
        }
        return string.Join(" · ", parts);
    }
}

/// <summary>
/// Built-in stdio Debug Adapter Protocol (DAP) catalog mirroring <see cref="LanguageServerCatalog"/>.
/// P0 ships <c>netcoredbg --interpreter=vscode</c>; P1 planned specs (<c>debugpy</c>, <c>codelldb</c>) are declared
/// in <see cref="Planned"/> for forward-compatible extensibility.
/// </summary>
public static class DebugAdapterCatalog
{
    private static DebugAdapterInstallRecipe Brew(string formula) =>
        new("brew", ["install", formula], InstallPlatforms.Unix, "Homebrew");

    public static DebugAdapterSpec NetCoreDbg { get; } = new(
        Id: "netcoredbg",
        DisplayName: ".NET (netcoredbg)",
        AdapterType: "coreclr",
        LanguageIds: ["csharp", "fsharp"],
        Executable: "netcoredbg",
        Arguments: ["--interpreter=vscode"])
    {
        IsSupported = true,
        ReleasesUrl = "https://github.com/Samsung/netcoredbg/releases",
        Install =
        [
            Brew("netcoredbg"),
            new("scoop", ["install", "netcoredbg"], InstallPlatforms.Windows, "Scoop"),
        ],
        ManualHints =
        [
            "Download from https://github.com/Samsung/netcoredbg/releases and place netcoredbg on PATH",
        ],
    };

    /// <summary>Active P0 adapters supported by Octopus.</summary>
    public static IReadOnlyList<DebugAdapterSpec> All { get; } = [NetCoreDbg];

    /// <summary>Planned P1 stdio DAP adapter specs (declared for extensibility; not launched in P0).</summary>
    public static IReadOnlyList<DebugAdapterSpec> Planned { get; } =
    [
        new("debugpy", "Python (debugpy)", "python", ["python"], "python3", ["-m", "debugpy.adapter"])
        {
            IsSupported = false,
            ReleasesUrl = "https://github.com/microsoft/debugpy",
            Install = [new("pip", ["install", "debugpy"], InstallPlatforms.All, "pip")],
        },
        new("codelldb", "Rust / C / C++ (CodeLLDB)", "lldb", ["rust", "c", "cpp"], "codelldb", [])
        {
            IsSupported = false,
            ReleasesUrl = "https://github.com/vadimcn/codelldb/releases",
        },
    ];

    public static DebugAdapterSpec Default => NetCoreDbg;

    public static DebugAdapterSpec? Find(string? id)
    {
        if (string.IsNullOrWhiteSpace(id)) return null;
        return All.FirstOrDefault(s => string.Equals(s.Id, id, StringComparison.OrdinalIgnoreCase));
    }

    public static IEnumerable<DebugAdapterSpec> ForLanguage(string languageId) =>
        All.Where(s => s.IsSupported && s.LanguageIds.Contains(languageId, StringComparer.OrdinalIgnoreCase));
}
