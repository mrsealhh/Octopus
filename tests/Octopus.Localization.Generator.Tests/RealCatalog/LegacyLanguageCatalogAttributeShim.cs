namespace TKCode.Arc.Localization;

/// <summary>
/// Test-only shim so the unmodified production AppLangResourceKind.cs can compile without TKCode.Arc.
/// </summary>
[AttributeUsage(AttributeTargets.Enum, Inherited = false)]
internal sealed class LanguageCatalogAttribute : Attribute
{
    public string? SourceLanguage { get; set; }
}
