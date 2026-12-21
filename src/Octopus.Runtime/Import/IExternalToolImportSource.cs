using Octopus.Core.Import;

namespace Octopus.Runtime.Import;

/// <summary>Read-only adapter that probes and scans one external coding-agent environment (Orca, T3 Code, …).</summary>
public interface IExternalToolImportSource
{
    ExternalImportSourceKind Kind { get; }

    /// <summary>Fast filesystem probe used to decide whether this tool is installed and has importable data.</summary>
    ExternalImportDetection Detect(string? customRootPath = null);

    /// <summary>Performs a complete read-only scan of the external tool without mutating any Octopus state.</summary>
    Task<ExternalImportScanResult> ScanAsync(
        string? customRootPath = null,
        string? profileId = null,
        int sessionMaxAgeDays = ExternalImportDefaults.SessionMaxAgeDays,
        CancellationToken cancellationToken = default);
}
