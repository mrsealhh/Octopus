using Microsoft.CodeAnalysis;

namespace Octopus.Localization.Generator;

internal static class LocalizationDiagnostics
{
    private const string Category = "Octopus.Localization";

    public static readonly DiagnosticDescriptor MissingUnit = new(
        id: "OCTOL101",
        title: "Missing localization unit",
        messageFormat: "Localization unit '{0}' is missing in '{1}' ({2}) for catalog '{3}'",
        category: Category,
        defaultSeverity: DiagnosticSeverity.Error,
        isEnabledByDefault: true);

    public static readonly DiagnosticDescriptor MissingTextElement = new(
        id: "OCTOL102",
        title: "Missing localization text element",
        messageFormat: "Localization unit '{0}' in '{1}' ({2}) is missing a <{3}> element",
        category: Category,
        defaultSeverity: DiagnosticSeverity.Error,
        isEnabledByDefault: true);

    public static readonly DiagnosticDescriptor InvalidXlf = new(
        id: "OCTOL103",
        title: "Invalid XLIFF localization file",
        messageFormat: "Failed to parse XLIFF file '{0}': {1}",
        category: Category,
        defaultSeverity: DiagnosticSeverity.Error,
        isEnabledByDefault: true);

    public static readonly DiagnosticDescriptor NoMatchingXlfFiles = new(
        id: "OCTOL104",
        title: "No XLIFF files found for language catalog",
        messageFormat: "No XLIFF (.xlf) localization files matched catalog '{0}'",
        category: Category,
        defaultSeverity: DiagnosticSeverity.Error,
        isEnabledByDefault: true);

    public static readonly DiagnosticDescriptor DuplicateUnit = new(
        id: "OCTOL105",
        title: "Duplicate localization unit",
        messageFormat: "Duplicate localization unit '{0}' in '{1}' ({2})",
        category: Category,
        defaultSeverity: DiagnosticSeverity.Warning,
        isEnabledByDefault: true);

    public static readonly DiagnosticDescriptor UnknownUnit = new(
        id: "OCTOL106",
        title: "Unknown localization unit",
        messageFormat: "Localization unit '{0}' in '{1}' ({2}) does not match any member of '{3}'",
        category: Category,
        defaultSeverity: DiagnosticSeverity.Warning,
        isEnabledByDefault: true);
}
