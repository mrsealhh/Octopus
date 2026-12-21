using System.Collections.Immutable;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Text;

namespace Octopus.Localization.Generator.Tests;

public sealed class GeneratorDiagnosticTests
{
    private static readonly MetadataReference[] CoreReferences =
    [
        MetadataReference.CreateFromFile(typeof(object).Assembly.Location),
        MetadataReference.CreateFromFile(typeof(Enumerable).Assembly.Location),
        MetadataReference.CreateFromFile(typeof(System.Globalization.CultureInfo).Assembly.Location),
        MetadataReference.CreateFromFile(Path.Combine(Path.GetDirectoryName(typeof(object).Assembly.Location)!, "System.Runtime.dll")),
    ];

    [Fact]
    public void MissingUnitInTargetXlf_ReportsOctol101ErrorOnMissingMember()
    {
        var source = """
            using Octopus.Localization;

            namespace Sample.Localization;

            [LanguageCatalog]
            public enum SampleLangResourceKind
            {
                Hello,
                MissingInChinese,
            }
            """;

        var enXlf = """
            <?xml version="1.0" encoding="utf-8"?>
            <xliff version="2.1" srcLang="en-US" xmlns="urn:oasis:names:tc:xliff:document:2.0">
              <file id="Sample.Localization.SampleLangResourceKind">
                <unit id="Hello"><segment><source>Hello</source></segment></unit>
                <unit id="MissingInChinese"><segment><source>Missing</source></segment></unit>
              </file>
            </xliff>
            """;

        var zhXlf = """
            <?xml version="1.0" encoding="utf-8"?>
            <xliff version="2.1" srcLang="en-US" trgLang="zh-CN" xmlns="urn:oasis:names:tc:xliff:document:2.0">
              <file id="Sample.Localization.SampleLangResourceKind">
                <unit id="Hello"><segment><source>Hello</source><target>你好</target></segment></unit>
              </file>
            </xliff>
            """;

        var result = RunGenerator(
            source,
            "/proj/Localization/SampleLangResourceKind.cs",
            ("/proj/Localization/en-US.xlf", enXlf),
            ("/proj/Localization/zh-CN.xlf", zhXlf));

        var error = Assert.Single(result.GeneratorDiagnostics, d => d.Id == "OCTOL101");
        Assert.Equal(DiagnosticSeverity.Error, error.Severity);
        Assert.Contains("MissingInChinese", error.GetMessage(), StringComparison.Ordinal);
        Assert.Contains("zh-CN.xlf", error.GetMessage(), StringComparison.Ordinal);
        var lineSpan = error.Location.GetLineSpan();
        Assert.Equal("/proj/Localization/SampleLangResourceKind.cs", lineSpan.Path);
        Assert.True(lineSpan.StartLinePosition.Line >= 6);
    }

    [Fact]
    public void MissingTargetElement_ReportsOctol102Error()
    {
        var source = """
            using Octopus.Localization;

            namespace Sample.Localization;

            [LanguageCatalog]
            public enum SampleLangResourceKind
            {
                Hello,
            }
            """;

        var zhXlf = """
            <?xml version="1.0" encoding="utf-8"?>
            <xliff version="2.1" srcLang="en-US" trgLang="zh-CN" xmlns="urn:oasis:names:tc:xliff:document:2.0">
              <file id="Sample.Localization.SampleLangResourceKind">
                <unit id="Hello"><segment><source>Hello</source></segment></unit>
              </file>
            </xliff>
            """;

        var result = RunGenerator(
            source,
            "/proj/Localization/SampleLangResourceKind.cs",
            ("/proj/Localization/zh-CN.xlf", zhXlf));

        Assert.Contains(result.GeneratorDiagnostics, d => d.Id == "OCTOL102" && d.Severity == DiagnosticSeverity.Error);
    }

    [Fact]
    public void MalformedXlf_ReportsOctol103Error()
    {
        var source = """
            using Octopus.Localization;

            namespace Sample.Localization;

            [LanguageCatalog]
            public enum SampleLangResourceKind
            {
                Hello,
            }
            """;

        var result = RunGenerator(
            source,
            "/proj/Localization/SampleLangResourceKind.cs",
            ("/proj/Localization/en-US.xlf", "<xliff><unclosed></xliff>"));

        Assert.Contains(result.GeneratorDiagnostics, d => d.Id == "OCTOL103" && d.Severity == DiagnosticSeverity.Error);
        Assert.Contains(result.GeneratorDiagnostics, d => d.Id == "OCTOL104" && d.Severity == DiagnosticSeverity.Error);
    }

    [Fact]
    public void DuplicateAndUnknownUnits_ReportOctol105AndOctol106Warnings()
    {
        var source = """
            using Octopus.Localization;

            namespace Sample.Localization;

            [LanguageCatalog]
            public enum SampleLangResourceKind
            {
                Hello,
            }
            """;

        var enXlf = """
            <?xml version="1.0" encoding="utf-8"?>
            <xliff version="2.1" srcLang="en-US" xmlns="urn:oasis:names:tc:xliff:document:2.0">
              <file id="Sample.Localization.SampleLangResourceKind">
                <unit id="Hello"><segment><source>Hello</source></segment></unit>
                <unit id="Hello"><segment><source>Hello again</source></segment></unit>
                <unit id="OrphanKey"><segment><source>Orphan</source></segment></unit>
              </file>
            </xliff>
            """;

        var result = RunGenerator(
            source,
            "/proj/Localization/SampleLangResourceKind.cs",
            ("/proj/Localization/en-US.xlf", enXlf));

        Assert.Contains(result.GeneratorDiagnostics, d => d.Id == "OCTOL105" && d.Severity == DiagnosticSeverity.Warning);
        Assert.Contains(result.GeneratorDiagnostics, d => d.Id == "OCTOL106" && d.Severity == DiagnosticSeverity.Warning);
        Assert.Empty(result.CompilationDiagnostics.Where(d => d.Severity == DiagnosticSeverity.Error));
    }

    [Fact]
    public void NonContiguousEnum_CustomAttributes_AndAdjacentXlf_CompileWithoutDiagnostics()
    {
        var source = """
            using Octopus.Localization;

            namespace Sample.Custom;

            [LanguageCatalog(DefaultLanguage = "zh-CN", ResourceClassName = "CustomStrings")]
            public enum CustomKey
            {
                Alpha = 10,
                Beta = 42,
            }
            """;

        var enXlf = """
            <?xml version="1.0" encoding="utf-8"?>
            <xliff version="2.1" srcLang="en-US" xmlns="urn:oasis:names:tc:xliff:document:2.0">
              <file>
                <unit id="Alpha"><segment><source>Alpha {0}</source></segment></unit>
                <unit id="Beta"><segment><source>Beta</source></segment></unit>
              </file>
            </xliff>
            """;

        var zhXlf = """
            <?xml version="1.0" encoding="utf-8"?>
            <xliff version="2.1" srcLang="en-US" trgLang="zh-CN" xmlns="urn:oasis:names:tc:xliff:document:2.0">
              <file>
                <unit id="Alpha"><segment><source>Alpha {0}</source><target>甲 {0}</target></segment></unit>
                <unit id="Beta"><segment><source>Beta</source><target>乙</target></segment></unit>
              </file>
            </xliff>
            """;

        var result = RunGenerator(
            source,
            "/proj/Custom/CustomKey.cs",
            ("/proj/Custom/en-US.xlf", enXlf),
            ("/proj/Custom/zh-CN.xlf", zhXlf));

        Assert.Empty(result.GeneratorDiagnostics);
        Assert.Empty(result.CompilationDiagnostics.Where(d => d.Severity == DiagnosticSeverity.Error));
        var generated = Assert.Single(result.GeneratedSources, s => s.HintName == "Sample.Custom.CustomStrings.g.cs");
        Assert.Contains("=> 0,", generated.SourceText.ToString(), StringComparison.Ordinal);
        Assert.Contains("=> 1,", generated.SourceText.ToString(), StringComparison.Ordinal);
        Assert.Contains("new(\"zh-CN\"", generated.SourceText.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void RealAppAndMobileCatalogs_WithOctopusLocalizationAttribute_GenerateWithZeroDiagnostics()
    {
        var repoRoot = FindRepoRoot();

        VerifyRealCatalog(
            Path.Combine(repoRoot, "src/Octopus.App/Localization/AppLangResourceKind.cs"),
            Path.Combine(repoRoot, "src/Octopus.App/Localization/en-US.xlf"),
            Path.Combine(repoRoot, "src/Octopus.App/Localization/zh-CN.xlf"),
            "Octopus.App.Localization.AppLangResources.g.cs");

        VerifyRealCatalog(
            Path.Combine(repoRoot, "src/Octopus.Mobile/Localization/MobileLangResourceKind.cs"),
            Path.Combine(repoRoot, "src/Octopus.Mobile/Localization/en-US.xlf"),
            Path.Combine(repoRoot, "src/Octopus.Mobile/Localization/zh-CN.xlf"),
            "Octopus.Mobile.Localization.MobileLangResources.g.cs");
    }

    [Fact]
    public void IncrementalPipeline_CachesOutputWhenInputsAreUnchanged()
    {
        var source = """
            using Octopus.Localization;

            namespace Sample.Cache;

            [LanguageCatalog]
            public enum CacheLangResourceKind
            {
                Title,
            }
            """;

        var enXlf = """
            <?xml version="1.0" encoding="utf-8"?>
            <xliff version="2.1" srcLang="en-US" xmlns="urn:oasis:names:tc:xliff:document:2.0">
              <file id="Sample.Cache.CacheLangResourceKind">
                <unit id="Title"><segment><source>Title</source></segment></unit>
              </file>
            </xliff>
            """;

        var compilation = CSharpCompilation.Create(
            "CacheTest",
            [CSharpSyntaxTree.ParseText(source, path: "/proj/CacheLangResourceKind.cs", cancellationToken: TestContext.Current.CancellationToken)],
            CoreReferences,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));

        var additionalTexts = ImmutableArray.Create<AdditionalText>(
            new InMemoryAdditionalText("/proj/en-US.xlf", enXlf));

        var generator = new LocalizationGenerator().AsSourceGenerator();
        var options = new GeneratorDriverOptions(
            IncrementalGeneratorOutputKind.None,
            trackIncrementalGeneratorSteps: true);

        GeneratorDriver driver = CSharpGeneratorDriver.Create(
            [generator],
            additionalTexts,
            driverOptions: options);

        driver = driver.RunGenerators(compilation, TestContext.Current.CancellationToken);
        var secondRun = driver.RunGenerators(
            compilation.Clone(),
            TestContext.Current.CancellationToken).GetRunResult();

        var generatorRun = Assert.Single(secondRun.Results);
        Assert.NotEmpty(generatorRun.TrackedOutputSteps);
        foreach (var (_, steps) in generatorRun.TrackedOutputSteps)
        {
            foreach (var step in steps)
            {
                foreach (var (_, reason) in step.Outputs)
                {
                    Assert.True(
                        reason is IncrementalStepRunReason.Cached or IncrementalStepRunReason.Unchanged,
                        $"Expected cached or unchanged incremental output, got {reason}.");
                }
            }
        }
    }

    private static void VerifyRealCatalog(
        string enumPath,
        string enXlfPath,
        string zhXlfPath,
        string expectedHintName)
    {
        var enumSource = File.ReadAllText(enumPath)
            .Replace("using TKCode.Arc.Localization;", "using Octopus.Localization;", StringComparison.Ordinal);

        var result = RunGenerator(
            enumSource,
            enumPath,
            (enXlfPath, File.ReadAllText(enXlfPath)),
            (zhXlfPath, File.ReadAllText(zhXlfPath)));

        Assert.Empty(result.GeneratorDiagnostics);
        Assert.Empty(result.CompilationDiagnostics.Where(d => d.Severity == DiagnosticSeverity.Error));
        Assert.Contains(result.GeneratedSources, s => s.HintName == expectedHintName);
    }

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "Octopus.slnx")))
            {
                return dir.FullName;
            }

            dir = dir.Parent;
        }

        throw new InvalidOperationException("Could not locate repository root containing Octopus.slnx.");
    }

    private static DriverRunOutcome RunGenerator(
        string source,
        string sourcePath,
        params (string Path, string Content)[] xlfFiles)
    {
        var syntaxTree = CSharpSyntaxTree.ParseText(
            source,
            new CSharpParseOptions(LanguageVersion.Latest),
            path: sourcePath,
            cancellationToken: TestContext.Current.CancellationToken);

        var compilation = CSharpCompilation.Create(
            "LocalizationGeneratorTestAssembly",
            [syntaxTree],
            CoreReferences,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));

        var additionalTexts = xlfFiles
            .Select(f => (AdditionalText)new InMemoryAdditionalText(f.Path, f.Content))
            .ToImmutableArray();

        GeneratorDriver driver = CSharpGeneratorDriver.Create(
            [new LocalizationGenerator().AsSourceGenerator()],
            additionalTexts);

        driver = driver.RunGeneratorsAndUpdateCompilation(
            compilation,
            out var outputCompilation,
            out var generatorDiagnostics,
            TestContext.Current.CancellationToken);

        var runResult = driver.GetRunResult();
        return new DriverRunOutcome(
            generatorDiagnostics,
            outputCompilation.GetDiagnostics(TestContext.Current.CancellationToken),
            runResult.Results[0].GeneratedSources);
    }

    private sealed record DriverRunOutcome(
        ImmutableArray<Diagnostic> GeneratorDiagnostics,
        ImmutableArray<Diagnostic> CompilationDiagnostics,
        ImmutableArray<GeneratedSourceResult> GeneratedSources);

    private sealed class InMemoryAdditionalText : AdditionalText
    {
        private readonly SourceText _text;

        public InMemoryAdditionalText(string path, string content)
        {
            Path = path;
            _text = SourceText.From(content, Encoding.UTF8);
        }

        public override string Path { get; }

        public override SourceText GetText(CancellationToken cancellationToken = default) => _text;
    }
}
