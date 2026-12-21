using System.Globalization;
using System.Text;

namespace Octopus.App.Files;

/// <summary>
/// Normalized text document metadata preserving BOM, dominant line endings (<c>\r\n</c>, <c>\r</c>, or <c>\n</c>),
/// and strict UTF-8 encoding detection for <see cref="AwFileTabState"/>.
/// </summary>
internal sealed record AwCodeFileText(string Text, bool HasBom, string NewLine, bool HasMixedNewLines)
{
    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
    private static readonly UTF8Encoding PlainUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: false);
    private static readonly string[] ByteSizeUnits = ["B", "KB", "MB", "GB", "TB"];

    public static AwCodeFileText Empty { get; } = new(string.Empty, HasBom: false, NewLine: "\n", HasMixedNewLines: false);

    /// <summary>
    /// Decodes <paramref name="bytes"/> as strict UTF-8 (recording UTF-8 BOM and dominant line endings).
    /// Returns <see langword="false"/> when the bytes are not valid UTF-8 and identifies the probable encoding name.
    /// </summary>
    public static bool TryDecode(byte[] bytes, out AwCodeFileText document, out string detectedEncodingName)
    {
        ArgumentNullException.ThrowIfNull(bytes);
        document = Empty;

        if (bytes.Length >= 4 && bytes[0] == 0xFF && bytes[1] == 0xFE && bytes[2] == 0x00 && bytes[3] == 0x00)
        {
            detectedEncodingName = "UTF-32 LE";
            return false;
        }

        if (bytes.Length >= 4 && bytes[0] == 0x00 && bytes[1] == 0x00 && bytes[2] == 0xFE && bytes[3] == 0xFF)
        {
            detectedEncodingName = "UTF-32 BE";
            return false;
        }

        if (bytes.Length >= 2 && bytes[0] == 0xFF && bytes[1] == 0xFE)
        {
            detectedEncodingName = "UTF-16 LE";
            return false;
        }

        if (bytes.Length >= 2 && bytes[0] == 0xFE && bytes[1] == 0xFF)
        {
            detectedEncodingName = "UTF-16 BE";
            return false;
        }

        var hasBom = bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF;
        string raw;
        try
        {
            raw = StrictUtf8.GetString(bytes, hasBom ? 3 : 0, bytes.Length - (hasBom ? 3 : 0));
        }
        catch (DecoderFallbackException)
        {
            detectedEncodingName = "Non-UTF-8 (Latin-1)";
            return false;
        }

        detectedEncodingName = hasBom ? "UTF-8 with BOM" : "UTF-8";
        document = FromRawText(raw, hasBom);
        return true;
    }

    /// <summary>Detects dominant line ending style from already-decoded text.</summary>
    public static AwCodeFileText FromRawText(string raw, bool hasBom = false)
    {
        var crlf = 0;
        var lf = 0;
        var cr = 0;
        for (var i = 0; i < raw.Length; i++)
        {
            if (raw[i] == '\r')
            {
                if (i + 1 < raw.Length && raw[i + 1] == '\n')
                {
                    crlf++;
                    i++;
                }
                else
                {
                    cr++;
                }
            }
            else if (raw[i] == '\n')
            {
                lf++;
            }
        }

        var newLine = crlf > lf && crlf >= cr
            ? "\r\n"
            : cr > lf && cr > crlf
                ? "\r"
                : "\n";
        var mixed = (crlf > 0 ? 1 : 0) + (lf > 0 ? 1 : 0) + (cr > 0 ? 1 : 0) > 1;
        var normalized = crlf + cr == 0
            ? raw
            : raw.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');
        return new AwCodeFileText(normalized, hasBom, newLine, mixed);
    }

    /// <summary>Best-effort decoding for non-UTF-8 bytes used for read-only display and Convert-to-UTF-8.</summary>
    public static string DecodeNonUtf8BestEffort(byte[]? bytes, string fallback)
    {
        if (bytes is not { Length: > 0 })
        {
            return fallback;
        }

        string raw;
        if (bytes.Length >= 4 && bytes[0] == 0xFF && bytes[1] == 0xFE && bytes[2] == 0x00 && bytes[3] == 0x00)
        {
            raw = Encoding.UTF32.GetString(bytes, 4, bytes.Length - 4);
        }
        else if (bytes.Length >= 2 && bytes[0] == 0xFF && bytes[1] == 0xFE)
        {
            raw = Encoding.Unicode.GetString(bytes, 2, bytes.Length - 2);
        }
        else if (bytes.Length >= 2 && bytes[0] == 0xFE && bytes[1] == 0xFF)
        {
            raw = Encoding.BigEndianUnicode.GetString(bytes, 2, bytes.Length - 2);
        }
        else
        {
            raw = Encoding.Latin1.GetString(bytes);
        }

        return raw.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');
    }

    public static string ApplyNewLine(string text, string newLine)
    {
        if (string.IsNullOrEmpty(text))
        {
            return string.Empty;
        }

        var body = text.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');
        return string.Equals(newLine, "\n", StringComparison.Ordinal)
            ? body
            : body.Replace("\n", newLine, StringComparison.Ordinal);
    }

    public static byte[] Encode(string text, bool hasBom, string newLine)
    {
        var body = ApplyNewLine(text, newLine);
        var encoded = PlainUtf8.GetBytes(body);
        if (!hasBom)
        {
            return encoded;
        }

        var withBom = new byte[encoded.Length + 3];
        withBom[0] = 0xEF;
        withBom[1] = 0xBB;
        withBom[2] = 0xBF;
        encoded.CopyTo(withBom, 3);
        return withBom;
    }

    public static int CountLines(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return 0;
        }

        var lines = 1;
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (c == '\n')
            {
                if (i + 1 < text.Length)
                {
                    lines++;
                }
            }
            else if (c == '\r')
            {
                if (i + 1 < text.Length && text[i + 1] == '\n')
                {
                    i++;
                }

                if (i + 1 < text.Length)
                {
                    lines++;
                }
            }
        }

        return lines;
    }

    public static string FormatByteSize(long bytes)
    {
        if (bytes <= 0)
        {
            return "0 B";
        }

        var value = (double)bytes;
        var unitIndex = 0;
        while (value >= 1024.0 && unitIndex < ByteSizeUnits.Length - 1)
        {
            value /= 1024.0;
            unitIndex++;
        }

        return unitIndex == 0
            ? string.Create(CultureInfo.InvariantCulture, $"{bytes} B")
            : string.Create(CultureInfo.InvariantCulture, $"{value:0.#} {ByteSizeUnits[unitIndex]}");
    }
}
