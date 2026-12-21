using System.Text;
using System.Xml;
using System.Xml.Linq;

namespace Octopus.Localization.Generator;

/// <summary>
/// Parses XLIFF 2.0 / 2.1 localization files into equatable immutable models.
/// </summary>
internal static class XlfParser
{
    public static XlfDocumentModel Parse(string path, string content)
    {
        var fileName = Path.GetFileName(path);
        var directory = NormalizeDirectory(Path.GetDirectoryName(path));
        var fallbackTag = LanguageTagNormalizer.Normalize(Path.GetFileNameWithoutExtension(path));

        XDocument document;
        try
        {
            document = XDocument.Parse(content, LoadOptions.PreserveWhitespace | LoadOptions.SetLineInfo);
        }
        catch (XmlException ex)
        {
            return new XlfDocumentModel(
                path,
                fileName,
                directory,
                fallbackTag,
                isTargetFile: false,
                sourceLanguage: null,
                parseError: ex.Message,
                sections: EquatableArray<XlfFileSectionModel>.Empty);
        }

        var root = document.Root;
        if (root is null || !string.Equals(root.Name.LocalName, "xliff", StringComparison.Ordinal))
        {
            return new XlfDocumentModel(
                path,
                fileName,
                directory,
                fallbackTag,
                isTargetFile: false,
                sourceLanguage: null,
                parseError: "Root element must be <xliff>.",
                sections: EquatableArray<XlfFileSectionModel>.Empty);
        }

        var srcLangAttr = (string?)root.Attribute("srcLang");
        var trgLangAttr = (string?)root.Attribute("trgLang");

        var sourceLanguage = LanguageTagNormalizer.Normalize(srcLangAttr);
        var targetLanguage = LanguageTagNormalizer.Normalize(trgLangAttr);

        var isTargetFile = !string.IsNullOrEmpty(targetLanguage);
        var languageTag = isTargetFile
            ? targetLanguage
            : (!string.IsNullOrEmpty(sourceLanguage) ? sourceLanguage : fallbackTag);

        var textElementName = isTargetFile ? "target" : "source";
        var sections = new List<XlfFileSectionModel>();

        foreach (var fileElement in root.Elements())
        {
            if (!string.Equals(fileElement.Name.LocalName, "file", StringComparison.Ordinal))
            {
                continue;
            }

            var fileId = ((string?)fileElement.Attribute("id"))?.Trim();
            if (string.IsNullOrEmpty(fileId))
            {
                fileId = null;
            }

            var seen = new HashSet<string>(StringComparer.Ordinal);
            var units = new List<XlfUnitModel>();

            CollectUnits(fileElement, textElementName, seen, units);
            sections.Add(new XlfFileSectionModel(fileId, new EquatableArray<XlfUnitModel>(units.ToArray())));
        }

        return new XlfDocumentModel(
            path,
            fileName,
            directory,
            languageTag,
            isTargetFile,
            string.IsNullOrEmpty(sourceLanguage) ? null : sourceLanguage,
            parseError: null,
            sections: new EquatableArray<XlfFileSectionModel>(sections.ToArray()));
    }

    private static void CollectUnits(
        XElement container,
        string textElementName,
        HashSet<string> seen,
        List<XlfUnitModel> units)
    {
        foreach (var child in container.Elements())
        {
            var localName = child.Name.LocalName;
            if (string.Equals(localName, "group", StringComparison.Ordinal))
            {
                CollectUnits(child, textElementName, seen, units);
                continue;
            }

            if (!string.Equals(localName, "unit", StringComparison.Ordinal))
            {
                continue;
            }

            var unitId = ((string?)child.Attribute("id"))?.Trim();
            if (string.IsNullOrEmpty(unitId))
            {
                continue;
            }

            var lineNumber = child is IXmlLineInfo lineInfo && lineInfo.HasLineInfo() ? lineInfo.LineNumber : 0;
            var isDuplicate = !seen.Add(unitId!);

            var missingElement = true;
            var textBuilder = new StringBuilder();

            foreach (var segment in child.Elements())
            {
                if (!string.Equals(segment.Name.LocalName, "segment", StringComparison.Ordinal))
                {
                    continue;
                }

                var valueElement = FindChild(segment, textElementName);
                if (valueElement is null)
                {
                    continue;
                }

                missingElement = false;
                textBuilder.Append(valueElement.Value);
            }

            units.Add(new XlfUnitModel(
                unitId!,
                missingElement ? null : textBuilder.ToString(),
                missingElement,
                isDuplicate,
                lineNumber));
        }
    }

    private static XElement? FindChild(XElement parent, string localName)
    {
        foreach (var element in parent.Elements())
        {
            if (string.Equals(element.Name.LocalName, localName, StringComparison.Ordinal))
            {
                return element;
            }
        }

        return null;
    }

    internal static string NormalizeDirectory(string? directory)
    {
        if (string.IsNullOrEmpty(directory))
        {
            return string.Empty;
        }

        return directory!.Replace('\\', '/').TrimEnd('/');
    }
}
