using System.IO.Compression;
using System.Text;
using Octopus.Core.Plugins;
using Octopus.Plugins.Catalog;
using Octopus.Plugins.Manifests;
using Octopus.Plugins.Packages;
using Xunit;

namespace Octopus.Plugins.Tests;

public sealed class PluginEngineVersionTests : IDisposable
{
    private readonly TempAppPaths _app = new();
    private readonly MemoryPluginState _state = new();
    private readonly PluginPaths _paths;

    public PluginEngineVersionTests()
    {
        _paths = new PluginPaths(_app);
    }

    public void Dispose() => _app.Dispose();

    private string BuildPackageZip(string manifestJson)
    {
        var file = Path.Combine(_app.Root, $"{Guid.NewGuid():N}.octoplugin");
        using var zip = ZipFile.Open(file, ZipArchiveMode.Create);
        using var stream = zip.CreateEntry("plugin.json").Open();
        stream.Write(Encoding.UTF8.GetBytes(manifestJson));
        return file;
    }

    private static string ManifestWithEngine(string id, string? engineRange = null, int api = 0, string? octopusRange = null)
    {
        var engineParts = new List<string> { $"\"api\": {api}" };
        if (engineRange is not null) engineParts.Add($"\"engine\": \"{engineRange}\"");
        if (octopusRange is not null) engineParts.Add($"\"octopus\": \"{octopusRange}\"");
        return $$"""
            {
              "schema": 1,
              "id": "{{id}}",
              "name": "Test Plugin",
              "version": "1.0.0",
              "description": "Engine compatibility test plugin.",
              "publisher": "acme",
              "engines": { {{string.Join(", ", engineParts)}} }
            }
            """;
    }

    [Fact]
    public void ManifestReader_Parses_Engine_Range_And_Rejects_Malformed_Range()
    {
        var validDir = Package.Write(Path.Combine(_app.Root, "acme.valid"), ManifestWithEngine("acme.valid", ">=2.0.0 <3.0.0"));
        var valid = PluginManifestReader.ReadPackage(validDir, PluginSource.File, requireDirectoryName: true);
        Assert.True(valid.IsValid, string.Join("\n", valid.Issues));
        Assert.Empty(valid.Issues);
        Assert.Equal(">=2.0.0 <3.0.0", valid.Manifest!.Engines.Engine);

        var invalidDir = Package.Write(Path.Combine(_app.Root, "acme.bad"), ManifestWithEngine("acme.bad", "not-a-valid-range"));
        var invalid = PluginManifestReader.ReadPackage(invalidDir, PluginSource.File, requireDirectoryName: true);
        Assert.False(invalid.IsValid);
        Assert.Contains(invalid.Issues, i => i.Severity == IssueSeverity.Error && i.Path == "$.engines.engine");
    }

    [Fact]
    public void CompatibilityCheck_Evaluates_Dedicated_EngineVersion_Independently_From_AppVersion()
    {
        var host = new PluginHostInfo(PluginApi.CurrentVersion, new SemanticVersion(1, 0, 0), new SemanticVersion(2, 0, 0));

        var okDir = Package.Write(Path.Combine(_app.Root, "acme.ok"), ManifestWithEngine("acme.ok", ">=2.0.0"));
        var okManifest = PluginManifestReader.ReadPackage(okDir, PluginSource.File, requireDirectoryName: true).Manifest!;
        Assert.Null(PluginCompatibility.Check(okManifest, host));

        var tooNewDir = Package.Write(Path.Combine(_app.Root, "acme.newer"), ManifestWithEngine("acme.newer", ">=2.1.0"));
        var tooNewManifest = PluginManifestReader.ReadPackage(tooNewDir, PluginSource.File, requireDirectoryName: true).Manifest!;
        var tooNewReason = PluginCompatibility.Check(tooNewManifest, host);
        Assert.NotNull(tooNewReason);
        Assert.Contains(">=2.1.0", tooNewReason);
        Assert.Contains("2.0.0", tooNewReason);

        var tooOldDir = Package.Write(Path.Combine(_app.Root, "acme.old"), ManifestWithEngine("acme.old", "<2.0.0"));
        var tooOldManifest = PluginManifestReader.ReadPackage(tooOldDir, PluginSource.File, requireDirectoryName: true).Manifest!;
        var tooOldReason = PluginCompatibility.Check(tooOldManifest, host);
        Assert.NotNull(tooOldReason);
        Assert.Contains("<2.0.0", tooOldReason);
    }

    [Fact]
    public void Catalog_Marks_Plugin_Incompatible_When_Engine_Version_Does_Not_Satisfy_Range()
    {
        Package.Write(_paths.PackageDirectoryOf("acme.v2"), ManifestWithEngine("acme.v2", ">=2.0.0"));
        Package.Write(_paths.PackageDirectoryOf("acme.v3"), ManifestWithEngine("acme.v3", ">=3.0.0"));

        var hostV2 = new PluginHostInfo(PluginApi.CurrentVersion, new SemanticVersion(1, 0, 0), new SemanticVersion(2, 0, 0));
        var catalogV2 = new PluginCatalog(_paths, _state, hostV2, new PluginCatalogOptions());
        catalogV2.Refresh();

        Assert.Equal(PluginStatus.Disabled, catalogV2.Find("acme.v2")!.Status);
        var v3Pkg = catalogV2.Find("acme.v3")!;
        Assert.Equal(PluginStatus.Incompatible, v3Pkg.Status);
        Assert.Contains(v3Pkg.Issues, i => i.Message.Contains("plugin engine >=3.0.0"));

        var hostV3 = new PluginHostInfo(PluginApi.CurrentVersion, new SemanticVersion(1, 0, 0), new SemanticVersion(3, 0, 0));
        var catalogV3 = new PluginCatalog(_paths, _state, hostV3, new PluginCatalogOptions());
        catalogV3.Refresh();

        Assert.Equal(PluginStatus.Disabled, catalogV3.Find("acme.v3")!.Status);
    }

    [Fact]
    public void Installer_Blocks_Incompatible_Plugin_At_Stage_And_Install_Time()
    {
        var host = new PluginHostInfo(PluginApi.CurrentVersion, new SemanticVersion(1, 0, 0), new SemanticVersion(2, 0, 0));
        var installer = new PluginInstaller(_paths, host);

        var incompatibleZip = BuildPackageZip(ManifestWithEngine("acme.future-engine", ">=3.0.0"));
        var stagedIncompatible = installer.Stage(incompatibleZip);

        Assert.True(stagedIncompatible.Result.IsValid);
        Assert.True(stagedIncompatible.IsIncompatible);
        Assert.False(stagedIncompatible.CanInstall);
        Assert.Contains("plugin engine >=3.0.0", stagedIncompatible.IncompatibilityReason);

        var ex = Assert.Throws<PluginPackageException>(() => installer.Install(stagedIncompatible));
        Assert.Contains("plugin engine >=3.0.0", ex.Message);
        Assert.False(Directory.Exists(_paths.PackageDirectoryOf("acme.future-engine")));

        installer.Discard(stagedIncompatible);

        var compatibleZip = BuildPackageZip(ManifestWithEngine("acme.current-engine", ">=2.0.0"));
        var stagedCompatible = installer.Stage(compatibleZip);
        Assert.False(stagedCompatible.IsIncompatible);
        Assert.True(stagedCompatible.CanInstall);

        var installedDir = installer.Install(stagedCompatible);
        Assert.True(Directory.Exists(installedDir));
    }

    [Fact]
    public void Builtin_Telemetry_And_Agent_Skill_Template_Declare_Current_Engine_Range()
    {
        var repoRoot = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", ".."));
        var host = PluginHostInfo.Current(new SemanticVersion(1, 0, 0));

        var telemetryDir = Path.Combine(repoRoot, "src", "Octopus.App", "BuiltinPlugins", "octopus.session-telemetry");
        var telemetry = PluginManifestReader.ReadPackage(telemetryDir, PluginSource.Builtin, requireDirectoryName: true);
        Assert.True(telemetry.IsValid, string.Join("\n", telemetry.Issues));
        Assert.Equal(">=2.7.0", telemetry.Manifest!.Engines.Engine);
        Assert.Null(PluginCompatibility.Check(telemetry.Manifest, host));

        var templateDir = Path.Combine(repoRoot, "src", "Octopus.App", "BuiltinSkills", "octopus-plugin", "templates", "agent-mcp-tools");
        var template = PluginManifestReader.ReadPackage(templateDir, PluginSource.File, requireDirectoryName: false);
        Assert.True(template.IsValid, string.Join("\n", template.Issues));
        Assert.Equal(">=2.0.0", template.Manifest!.Engines.Engine);
        Assert.Null(PluginCompatibility.Check(template.Manifest, host));
    }

    [Fact]
    public void Sibling_OctopusPlugins_Repository_Packages_Are_Valid_And_Target_Engine_V2()
    {
        var repoRoot = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", ".."));
        var pluginsRepo = Path.GetFullPath(Path.Combine(repoRoot, "..", "Octopus-Plugins"));
        Assert.SkipWhen(!Directory.Exists(pluginsRepo), "Sibling Octopus-Plugins workspace is not present.");

        var hostV2 = PluginHostInfo.Current(new SemanticVersion(1, 0, 0));
        var hostV1 = new PluginHostInfo(PluginApi.CurrentVersion, new SemanticVersion(1, 0, 0), new SemanticVersion(1, 0, 0));
        var installerV2 = new PluginInstaller(_paths, hostV2);
        var installerV1 = new PluginInstaller(_paths, hostV1);

        var pluginDirs = Directory.GetDirectories(pluginsRepo)
            .Where(d => File.Exists(Path.Combine(d, PluginApi.ManifestFileName)))
            .OrderBy(d => d, StringComparer.Ordinal)
            .ToList();

        Assert.NotEmpty(pluginDirs);
        foreach (var dir in pluginDirs)
        {
            var result = PluginManifestReader.ReadPackage(dir, PluginSource.File, requireDirectoryName: true);
            Assert.True(result.IsValid, $"{Path.GetFileName(dir)}: {string.Join("; ", result.Issues)}");
            Assert.Empty(result.Issues);
            Assert.NotNull(result.Manifest!.Engines.Engine);
            Assert.StartsWith(">=2.", result.Manifest.Engines.Engine, StringComparison.Ordinal);
            Assert.Null(PluginCompatibility.Check(result.Manifest, hostV2));
            Assert.NotNull(PluginCompatibility.Check(result.Manifest, hostV1));

            var zipPath = Path.Combine(pluginsRepo, "dist", $"{result.Manifest.Id}-{result.Manifest.Version}{PluginApi.PackageExtension}");
            Assert.True(File.Exists(zipPath), $"Missing built package: {zipPath}");

            var stagedV2 = installerV2.Stage(zipPath);
            try
            {
                Assert.True(stagedV2.CanInstall, $"{result.Manifest.Id} failed v2 stage: {stagedV2.IncompatibilityReason}");
                Assert.False(stagedV2.IsIncompatible);
            }
            finally
            {
                installerV2.Discard(stagedV2);
            }

            var stagedV1 = installerV1.Stage(zipPath);
            try
            {
                Assert.True(stagedV1.IsIncompatible, $"{result.Manifest.Id} should be blocked on engine 1.0.0");
                Assert.False(stagedV1.CanInstall);
            }
            finally
            {
                installerV1.Discard(stagedV1);
            }
        }
    }
}
