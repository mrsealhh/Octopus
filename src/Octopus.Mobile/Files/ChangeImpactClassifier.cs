namespace Octopus.Mobile.Files;

/// <summary>Intent-first grouping category for uncommitted changed files (design: octopus-mobile-product-design.md §4.4).</summary>
public enum ChangeImpactCategory
{
    CoreSource = 1,
    Test = 2,
    ConfigSensitive = 3,
    DocsStyle = 4,
}

/// <summary>Pure, NativeAOT-safe path classifier highlighting sensitive/config edits and grouping diffs by intent.</summary>
public static class ChangeImpactClassifier
{
    public static ChangeImpactCategory Classify(string? relativePath)
    {
        if (string.IsNullOrWhiteSpace(relativePath)) return ChangeImpactCategory.CoreSource;
        var norm = relativePath.Replace('\\', '/').Trim();
        var fileName = Path.GetFileName(norm);

        if (IsSensitiveConfig(norm, fileName))
        {
            return ChangeImpactCategory.ConfigSensitive;
        }

        if (IsTestPath(norm, fileName))
        {
            return ChangeImpactCategory.Test;
        }

        if (IsDocsPath(norm, fileName))
        {
            return ChangeImpactCategory.DocsStyle;
        }

        return ChangeImpactCategory.CoreSource;
    }

    public static bool IsSensitive(string? relativePath) => Classify(relativePath) == ChangeImpactCategory.ConfigSensitive;

    private static bool IsSensitiveConfig(string norm, string fileName)
    {
        if (fileName.StartsWith(".env", StringComparison.OrdinalIgnoreCase)
            || fileName.StartsWith("appsettings", StringComparison.OrdinalIgnoreCase)
            || fileName.StartsWith("Dockerfile", StringComparison.OrdinalIgnoreCase)
            || fileName.StartsWith("docker-compose", StringComparison.OrdinalIgnoreCase)
            || fileName.StartsWith("Directory.Build.", StringComparison.OrdinalIgnoreCase)
            || string.Equals(fileName, "Program.cs", StringComparison.OrdinalIgnoreCase)
            || string.Equals(fileName, "Startup.cs", StringComparison.OrdinalIgnoreCase)
            || string.Equals(fileName, "package.json", StringComparison.OrdinalIgnoreCase)
            || string.Equals(fileName, "global.json", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (fileName.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase)
            || fileName.EndsWith(".props", StringComparison.OrdinalIgnoreCase)
            || fileName.EndsWith(".targets", StringComparison.OrdinalIgnoreCase)
            || fileName.EndsWith(".config", StringComparison.OrdinalIgnoreCase)
            || fileName.EndsWith(".sql", StringComparison.OrdinalIgnoreCase)
            || fileName.EndsWith(".pem", StringComparison.OrdinalIgnoreCase)
            || fileName.EndsWith(".key", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return norm.Contains("/migrations/", StringComparison.OrdinalIgnoreCase)
            || norm.StartsWith("migrations/", StringComparison.OrdinalIgnoreCase)
            || norm.Contains(".github/workflows/", StringComparison.OrdinalIgnoreCase)
            || norm.Contains("secret", StringComparison.OrdinalIgnoreCase)
            || norm.Contains("credential", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsTestPath(string norm, string fileName) =>
        norm.StartsWith("tests/", StringComparison.OrdinalIgnoreCase)
        || norm.Contains("/tests/", StringComparison.OrdinalIgnoreCase)
        || norm.Contains(".Tests/", StringComparison.OrdinalIgnoreCase)
        || fileName.EndsWith("Tests.cs", StringComparison.OrdinalIgnoreCase)
        || fileName.EndsWith("Test.cs", StringComparison.OrdinalIgnoreCase)
        || fileName.Contains(".spec.", StringComparison.OrdinalIgnoreCase)
        || fileName.Contains(".test.", StringComparison.OrdinalIgnoreCase);

    private static bool IsDocsPath(string norm, string fileName) =>
        fileName.EndsWith(".md", StringComparison.OrdinalIgnoreCase)
        || fileName.EndsWith(".txt", StringComparison.OrdinalIgnoreCase)
        || fileName.EndsWith(".rst", StringComparison.OrdinalIgnoreCase)
        || fileName.EndsWith(".svg", StringComparison.OrdinalIgnoreCase)
        || fileName.EndsWith(".png", StringComparison.OrdinalIgnoreCase)
        || fileName.EndsWith(".jpg", StringComparison.OrdinalIgnoreCase)
        || norm.StartsWith("docs/", StringComparison.OrdinalIgnoreCase)
        || norm.Contains("/docs/", StringComparison.OrdinalIgnoreCase);
}
