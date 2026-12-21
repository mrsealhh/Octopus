using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Text;

namespace Octopus.Localization.Generator;

internal sealed class LocationInfo : IEquatable<LocationInfo>
{
    public LocationInfo(string filePath, TextSpan textSpan, LinePositionSpan lineSpan)
    {
        FilePath = filePath;
        TextSpan = textSpan;
        LineSpan = lineSpan;
    }

    public string FilePath { get; }

    public TextSpan TextSpan { get; }

    public LinePositionSpan LineSpan { get; }

    public Location ToLocation()
    {
        if (string.IsNullOrEmpty(FilePath))
        {
            return Location.None;
        }

        return Location.Create(FilePath, TextSpan, LineSpan);
    }

    public static LocationInfo FromLocation(Location? location)
    {
        if (location is null || !location.IsInSource)
        {
            return new LocationInfo(string.Empty, default, default);
        }

        var lineSpan = location.GetLineSpan();
        return new LocationInfo(lineSpan.Path ?? string.Empty, location.SourceSpan, lineSpan.Span);
    }

    public bool Equals(LocationInfo? other)
    {
        if (ReferenceEquals(this, other))
        {
            return true;
        }

        if (other is null)
        {
            return false;
        }

        return string.Equals(FilePath, other.FilePath, StringComparison.Ordinal)
            && TextSpan.Equals(other.TextSpan)
            && LineSpan.Equals(other.LineSpan);
    }

    public override bool Equals(object? obj) => obj is LocationInfo other && Equals(other);

    public override int GetHashCode()
    {
        unchecked
        {
            var hash = StringComparer.Ordinal.GetHashCode(FilePath);
            hash = (hash * 31) + TextSpan.GetHashCode();
            hash = (hash * 31) + LineSpan.GetHashCode();
            return hash;
        }
    }
}

internal sealed class CatalogMemberModel : IEquatable<CatalogMemberModel>
{
    public CatalogMemberModel(string name, long value, LocationInfo location)
    {
        Name = name;
        Value = value;
        Location = location;
    }

    public string Name { get; }

    public long Value { get; }

    public LocationInfo Location { get; }

    public bool Equals(CatalogMemberModel? other)
    {
        if (ReferenceEquals(this, other))
        {
            return true;
        }

        if (other is null)
        {
            return false;
        }

        return string.Equals(Name, other.Name, StringComparison.Ordinal)
            && Value == other.Value
            && Location.Equals(other.Location);
    }

    public override bool Equals(object? obj) => obj is CatalogMemberModel other && Equals(other);

    public override int GetHashCode()
    {
        unchecked
        {
            var hash = StringComparer.Ordinal.GetHashCode(Name);
            hash = (hash * 31) + Value.GetHashCode();
            hash = (hash * 31) + Location.GetHashCode();
            return hash;
        }
    }
}

internal sealed class CatalogModel : IEquatable<CatalogModel>
{
    public CatalogModel(
        string? @namespace,
        string enumName,
        string fullName,
        string resourceClassName,
        string accessibility,
        string sourceDirectory,
        string? sourceLanguageOverride,
        string? defaultLanguageOverride,
        bool isContiguousZeroBased,
        EquatableArray<CatalogMemberModel> members,
        LocationInfo enumLocation)
    {
        Namespace = @namespace;
        EnumName = enumName;
        FullName = fullName;
        ResourceClassName = resourceClassName;
        Accessibility = accessibility;
        SourceDirectory = sourceDirectory;
        SourceLanguageOverride = sourceLanguageOverride;
        DefaultLanguageOverride = defaultLanguageOverride;
        IsContiguousZeroBased = isContiguousZeroBased;
        Members = members;
        EnumLocation = enumLocation;
    }

    public string? Namespace { get; }

    public string EnumName { get; }

    public string FullName { get; }

    public string ResourceClassName { get; }

    public string Accessibility { get; }

    public string SourceDirectory { get; }

    public string? SourceLanguageOverride { get; }

    public string? DefaultLanguageOverride { get; }

    public bool IsContiguousZeroBased { get; }

    public EquatableArray<CatalogMemberModel> Members { get; }

    public LocationInfo EnumLocation { get; }

    public bool Equals(CatalogModel? other)
    {
        if (ReferenceEquals(this, other))
        {
            return true;
        }

        if (other is null)
        {
            return false;
        }

        return string.Equals(Namespace, other.Namespace, StringComparison.Ordinal)
            && string.Equals(EnumName, other.EnumName, StringComparison.Ordinal)
            && string.Equals(FullName, other.FullName, StringComparison.Ordinal)
            && string.Equals(ResourceClassName, other.ResourceClassName, StringComparison.Ordinal)
            && string.Equals(Accessibility, other.Accessibility, StringComparison.Ordinal)
            && string.Equals(SourceDirectory, other.SourceDirectory, StringComparison.Ordinal)
            && string.Equals(SourceLanguageOverride, other.SourceLanguageOverride, StringComparison.Ordinal)
            && string.Equals(DefaultLanguageOverride, other.DefaultLanguageOverride, StringComparison.Ordinal)
            && IsContiguousZeroBased == other.IsContiguousZeroBased
            && Members.Equals(other.Members)
            && EnumLocation.Equals(other.EnumLocation);
    }

    public override bool Equals(object? obj) => obj is CatalogModel other && Equals(other);

    public override int GetHashCode()
    {
        unchecked
        {
            var hash = StringComparer.Ordinal.GetHashCode(FullName);
            hash = (hash * 31) + StringComparer.Ordinal.GetHashCode(ResourceClassName);
            hash = (hash * 31) + StringComparer.Ordinal.GetHashCode(Accessibility);
            hash = (hash * 31) + StringComparer.Ordinal.GetHashCode(SourceDirectory);
            hash = (hash * 31) + (SourceLanguageOverride is null ? 0 : StringComparer.Ordinal.GetHashCode(SourceLanguageOverride));
            hash = (hash * 31) + (DefaultLanguageOverride is null ? 0 : StringComparer.Ordinal.GetHashCode(DefaultLanguageOverride));
            hash = (hash * 31) + IsContiguousZeroBased.GetHashCode();
            hash = (hash * 31) + Members.GetHashCode();
            hash = (hash * 31) + EnumLocation.GetHashCode();
            return hash;
        }
    }
}

internal sealed class XlfUnitModel : IEquatable<XlfUnitModel>
{
    public XlfUnitModel(string id, string? text, bool missingTextElement, bool isDuplicate, int lineNumber)
    {
        Id = id;
        Text = text;
        MissingTextElement = missingTextElement;
        IsDuplicate = isDuplicate;
        LineNumber = lineNumber;
    }

    public string Id { get; }

    public string? Text { get; }

    public bool MissingTextElement { get; }

    public bool IsDuplicate { get; }

    public int LineNumber { get; }

    public bool Equals(XlfUnitModel? other)
    {
        if (ReferenceEquals(this, other))
        {
            return true;
        }

        if (other is null)
        {
            return false;
        }

        return string.Equals(Id, other.Id, StringComparison.Ordinal)
            && string.Equals(Text, other.Text, StringComparison.Ordinal)
            && MissingTextElement == other.MissingTextElement
            && IsDuplicate == other.IsDuplicate
            && LineNumber == other.LineNumber;
    }

    public override bool Equals(object? obj) => obj is XlfUnitModel other && Equals(other);

    public override int GetHashCode()
    {
        unchecked
        {
            var hash = StringComparer.Ordinal.GetHashCode(Id);
            hash = (hash * 31) + (Text is null ? 0 : StringComparer.Ordinal.GetHashCode(Text));
            hash = (hash * 31) + MissingTextElement.GetHashCode();
            hash = (hash * 31) + IsDuplicate.GetHashCode();
            hash = (hash * 31) + LineNumber;
            return hash;
        }
    }
}

internal sealed class XlfFileSectionModel : IEquatable<XlfFileSectionModel>
{
    public XlfFileSectionModel(string? fileId, EquatableArray<XlfUnitModel> units)
    {
        FileId = fileId;
        Units = units;
    }

    public string? FileId { get; }

    public EquatableArray<XlfUnitModel> Units { get; }

    public bool Equals(XlfFileSectionModel? other)
    {
        if (ReferenceEquals(this, other))
        {
            return true;
        }

        if (other is null)
        {
            return false;
        }

        return string.Equals(FileId, other.FileId, StringComparison.Ordinal)
            && Units.Equals(other.Units);
    }

    public override bool Equals(object? obj) => obj is XlfFileSectionModel other && Equals(other);

    public override int GetHashCode()
    {
        unchecked
        {
            var hash = FileId is null ? 0 : StringComparer.Ordinal.GetHashCode(FileId);
            hash = (hash * 31) + Units.GetHashCode();
            return hash;
        }
    }
}

internal sealed class XlfDocumentModel : IEquatable<XlfDocumentModel>
{
    public XlfDocumentModel(
        string path,
        string fileName,
        string directory,
        string languageTag,
        bool isTargetFile,
        string? sourceLanguage,
        string? parseError,
        EquatableArray<XlfFileSectionModel> sections)
    {
        Path = path;
        FileName = fileName;
        Directory = directory;
        LanguageTag = languageTag;
        IsTargetFile = isTargetFile;
        SourceLanguage = sourceLanguage;
        ParseError = parseError;
        Sections = sections;
    }

    public string Path { get; }

    public string FileName { get; }

    public string Directory { get; }

    public string LanguageTag { get; }

    public bool IsTargetFile { get; }

    public string? SourceLanguage { get; }

    public string? ParseError { get; }

    public EquatableArray<XlfFileSectionModel> Sections { get; }

    public bool Equals(XlfDocumentModel? other)
    {
        if (ReferenceEquals(this, other))
        {
            return true;
        }

        if (other is null)
        {
            return false;
        }

        return string.Equals(Path, other.Path, StringComparison.Ordinal)
            && string.Equals(FileName, other.FileName, StringComparison.Ordinal)
            && string.Equals(Directory, other.Directory, StringComparison.Ordinal)
            && string.Equals(LanguageTag, other.LanguageTag, StringComparison.Ordinal)
            && IsTargetFile == other.IsTargetFile
            && string.Equals(SourceLanguage, other.SourceLanguage, StringComparison.Ordinal)
            && string.Equals(ParseError, other.ParseError, StringComparison.Ordinal)
            && Sections.Equals(other.Sections);
    }

    public override bool Equals(object? obj) => obj is XlfDocumentModel other && Equals(other);

    public override int GetHashCode()
    {
        unchecked
        {
            var hash = StringComparer.Ordinal.GetHashCode(Path);
            hash = (hash * 31) + StringComparer.Ordinal.GetHashCode(LanguageTag);
            hash = (hash * 31) + IsTargetFile.GetHashCode();
            hash = (hash * 31) + (SourceLanguage is null ? 0 : StringComparer.Ordinal.GetHashCode(SourceLanguage));
            hash = (hash * 31) + (ParseError is null ? 0 : StringComparer.Ordinal.GetHashCode(ParseError));
            hash = (hash * 31) + Sections.GetHashCode();
            return hash;
        }
    }
}
