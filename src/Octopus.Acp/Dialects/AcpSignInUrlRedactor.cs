using System.Buffers;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Octopus.Acp.Dialects;

internal static partial class AcpSignInUrlRedactor
{
    private const string Redacted = "[REDACTED_GOOGLE_SIGN_IN_URL]";

    public static bool ContainsSignInUrl(string? text) =>
        text is not null && GoogleSignInUrlRegex().IsMatch(text);

    public static string Redact(string? text) =>
        string.IsNullOrEmpty(text) ? text ?? "" : GoogleSignInUrlRegex().Replace(text, Redacted);

    public static JsonElement Redact(JsonElement data)
    {
        try
        {
            var buffer = new ArrayBufferWriter<byte>();
            using (var writer = new Utf8JsonWriter(buffer))
            {
                WriteRedactedElement(data, writer);
                writer.Flush();
            }
            using var document = JsonDocument.Parse(buffer.WrittenMemory);
            return document.RootElement.Clone();
        }
        catch
        {
            try
            {
                using var fallbackDocument = JsonDocument.Parse(Redact(data.GetRawText()));
                return fallbackDocument.RootElement.Clone();
            }
            catch
            {
                using var fallbackDocument = JsonDocument.Parse("\"[REDACTED_JSON]\"");
                return fallbackDocument.RootElement.Clone();
            }
        }
    }

    private static void WriteRedactedElement(JsonElement element, Utf8JsonWriter writer)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                writer.WriteStartObject();
                foreach (var property in element.EnumerateObject())
                {
                    writer.WritePropertyName(Redact(property.Name));
                    WriteRedactedElement(property.Value, writer);
                }
                writer.WriteEndObject();
                break;
            case JsonValueKind.Array:
                writer.WriteStartArray();
                foreach (var item in element.EnumerateArray())
                {
                    WriteRedactedElement(item, writer);
                }
                writer.WriteEndArray();
                break;
            case JsonValueKind.String:
                writer.WriteStringValue(Redact(element.GetString()));
                break;
            default:
                element.WriteTo(writer);
                break;
        }
    }

    [GeneratedRegex(@"https?:(?:\\/|/|\\u002[fF]){2}accounts\.google\.com(?::\d+)?(?=$|[?#""'<>}\]\s]|\\/|/|\\[""']|\\u00(?:2[fF]|3[fF]|23|22|20|09|0[aAdD]|3[cCeE]))(?:(?:\\/|/|\?|\#|\\u00(?:2[fF]|3[fF]|23))(?:\\/|\\u(?!(?:0022|0020|0009|000[aAdD]|003[cCeE]))[0-9a-fA-F]{4}|[^\\\s""'<>}\]])*)?", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex GoogleSignInUrlRegex();
}
