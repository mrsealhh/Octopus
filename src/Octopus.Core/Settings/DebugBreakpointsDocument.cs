namespace Octopus.Core.Settings;

/// <summary>Persisted per-project debug breakpoints stored in <c>debug-breakpoints.json</c>.</summary>
public sealed class DebugBreakpointsDocument
{
    public int Version { get; set; } = 1;

    /// <summary>Normalized project root -> (normalized file path -> sorted 1-based line numbers).</summary>
    public Dictionary<string, Dictionary<string, List<int>>> Projects { get; set; } = new(StringComparer.Ordinal);
}
