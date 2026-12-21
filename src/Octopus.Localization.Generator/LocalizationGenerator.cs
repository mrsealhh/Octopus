using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;

namespace Octopus.Localization.Generator;

/// <summary>
/// Incremental Roslyn source generator that turns [LanguageCatalog] enums and adjacent XLIFF (.xlf)
/// AdditionalFiles into NativeAOT-safe, zero-reflection static lookup classes.
/// </summary>
[Generator(LanguageNames.CSharp)]
public sealed class LocalizationGenerator : IIncrementalGenerator
{
    private const string PrimaryAttributeMetadataName = "Octopus.Localization.LanguageCatalogAttribute";
    private const string LegacyAttributeMetadataName = "TKCode.Arc.Localization.LanguageCatalogAttribute";

    public void Initialize(IncrementalGeneratorInitializationContext context)
    {
        context.RegisterPostInitializationOutput(static postInit =>
        {
            postInit.AddSource(
                "LanguageCatalogAttribute.g.cs",
                SourceText.From(LocalizationEmitter.AttributeSource, Encoding.UTF8));
        });

        var primaryCatalogs = SelectCatalogs(context, PrimaryAttributeMetadataName);
        var legacyCatalogs = SelectCatalogs(context, LegacyAttributeMetadataName);

        var xlfDocuments = context.AdditionalTextsProvider
            .Where(static file => file.Path.EndsWith(".xlf", StringComparison.OrdinalIgnoreCase))
            .Select(static (file, ct) =>
            {
                var text = file.GetText(ct)?.ToString();
                if (text is null)
                {
                    return null;
                }

                return XlfParser.Parse(file.Path, text);
            })
            .Where(static doc => doc is not null)
            .Select(static (doc, _) => doc!);

        // Report malformed XLIFF parse errors once per file.
        context.RegisterSourceOutput(xlfDocuments, static (spc, doc) =>
        {
            if (doc.ParseError is not null)
            {
                spc.ReportDiagnostic(Diagnostic.Create(
                    LocalizationDiagnostics.InvalidXlf,
                    Location.None,
                    doc.FileName,
                    doc.ParseError));
            }
        });

        var allXlfDocuments = xlfDocuments
            .Collect()
            .Select(static (docs, _) => new EquatableArray<XlfDocumentModel>(docs));

        RegisterCatalogOutput(context, primaryCatalogs, allXlfDocuments);
        RegisterCatalogOutput(context, legacyCatalogs, allXlfDocuments);
    }

    private static IncrementalValuesProvider<CatalogModel> SelectCatalogs(
        IncrementalGeneratorInitializationContext context,
        string attributeMetadataName)
    {
        return context.SyntaxProvider
            .ForAttributeWithMetadataName(
                attributeMetadataName,
                predicate: static (node, _) => node is EnumDeclarationSyntax,
                transform: static (attrContext, _) => CreateCatalogModel(attrContext))
            .Where(static model => model is not null)
            .Select(static (model, _) => model!);
    }

    private static void RegisterCatalogOutput(
        IncrementalGeneratorInitializationContext context,
        IncrementalValuesProvider<CatalogModel> catalogs,
        IncrementalValueProvider<EquatableArray<XlfDocumentModel>> allXlfDocuments)
    {
        context.RegisterSourceOutput(catalogs.Combine(allXlfDocuments), static (spc, pair) =>
        {
            var (catalog, docs) = pair;
            var source = LocalizationEmitter.EmitCatalog(spc, catalog, docs);
            if (source is not null)
            {
                var hintName = string.IsNullOrEmpty(catalog.Namespace)
                    ? $"{catalog.ResourceClassName}.g.cs"
                    : $"{catalog.Namespace}.{catalog.ResourceClassName}.g.cs";
                spc.AddSource(hintName, SourceText.From(source, Encoding.UTF8));
            }
        });
    }

    private static CatalogModel? CreateCatalogModel(GeneratorAttributeSyntaxContext context)
    {
        if (context.TargetSymbol is not INamedTypeSymbol enumSymbol || enumSymbol.TypeKind != TypeKind.Enum)
        {
            return null;
        }

        string? sourceLanguageOverride = null;
        string? defaultLanguageOverride = null;
        string? resourceClassNameOverride = null;

        foreach (var attribute in context.Attributes)
        {
            foreach (var named in attribute.NamedArguments)
            {
                var strValue = named.Value.Value as string;
                if (string.Equals(named.Key, "SourceLanguage", StringComparison.Ordinal))
                {
                    sourceLanguageOverride = strValue;
                }
                else if (string.Equals(named.Key, "DefaultLanguage", StringComparison.Ordinal))
                {
                    defaultLanguageOverride = strValue;
                }
                else if (string.Equals(named.Key, "ResourceClassName", StringComparison.Ordinal))
                {
                    resourceClassNameOverride = strValue;
                }
            }
        }

        var ns = enumSymbol.ContainingNamespace is { IsGlobalNamespace: false }
            ? enumSymbol.ContainingNamespace.ToDisplayString()
            : null;
        var enumName = enumSymbol.Name;
        var fullName = ns is null ? enumName : $"{ns}.{enumName}";
        var resourceClassName = ResolveResourceClassName(enumName, resourceClassNameOverride);
        var accessibility = enumSymbol.DeclaredAccessibility == Accessibility.Public ? "public" : "internal";

        var sourcePath = context.TargetNode.SyntaxTree.FilePath;
        var sourceDirectory = XlfParser.NormalizeDirectory(
            string.IsNullOrEmpty(sourcePath) ? null : Path.GetDirectoryName(sourcePath));

        var members = new List<CatalogMemberModel>();
        var isContiguousZeroBased = true;
        var expectedIndex = 0L;

        foreach (var member in enumSymbol.GetMembers())
        {
            if (member is not IFieldSymbol field || !field.HasConstantValue)
            {
                continue;
            }

            var numericValue = ConvertToInt64(field.ConstantValue);
            if (numericValue != expectedIndex)
            {
                isContiguousZeroBased = false;
            }

            expectedIndex++;
            var memberLocation = LocationInfo.FromLocation(field.Locations.FirstOrDefault());
            members.Add(new CatalogMemberModel(field.Name, numericValue, memberLocation));
        }

        var enumLocation = LocationInfo.FromLocation(enumSymbol.Locations.FirstOrDefault());

        return new CatalogModel(
            ns,
            enumName,
            fullName,
            resourceClassName,
            accessibility,
            sourceDirectory,
            sourceLanguageOverride,
            defaultLanguageOverride,
            isContiguousZeroBased,
            new EquatableArray<CatalogMemberModel>(members.ToArray()),
            enumLocation);
    }

    private static string ResolveResourceClassName(string enumName, string? explicitName)
    {
        if (!string.IsNullOrWhiteSpace(explicitName))
        {
            return explicitName!.Trim();
        }

        const string resourceKindSuffix = "ResourceKind";
        if (enumName.EndsWith(resourceKindSuffix, StringComparison.Ordinal) && enumName.Length > resourceKindSuffix.Length)
        {
            return enumName.Substring(0, enumName.Length - resourceKindSuffix.Length) + "Resources";
        }

        const string kindSuffix = "Kind";
        if (enumName.EndsWith(kindSuffix, StringComparison.Ordinal) && enumName.Length > kindSuffix.Length)
        {
            return enumName.Substring(0, enumName.Length - kindSuffix.Length) + "Resources";
        }

        return enumName + "Resources";
    }

    private static long ConvertToInt64(object? constantValue) => constantValue switch
    {
        sbyte v => v,
        byte v => v,
        short v => v,
        ushort v => v,
        int v => v,
        uint v => v,
        long v => v,
        ulong v => unchecked((long)v),
        _ => 0,
    };
}
