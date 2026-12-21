namespace Octopus.Core.Common;

/// <summary>Sniffs raster image MIME types from raw header bytes or Base64 prefixes.</summary>
public static class ImageMimeSniffer
{
    public static string? Sniff(ReadOnlySpan<byte> header)
    {
        if (header.Length >= 8
            && header[0] == 0x89 && header[1] == 'P' && header[2] == 'N' && header[3] == 'G'
            && header[4] == 0x0D && header[5] == 0x0A && header[6] == 0x1A && header[7] == 0x0A)
        {
            return "image/png";
        }
        if (header.Length >= 3 && header[0] == 0xFF && header[1] == 0xD8 && header[2] == 0xFF)
        {
            return "image/jpeg";
        }
        if (header.Length >= 6
            && header[0] == 'G' && header[1] == 'I' && header[2] == 'F' && header[3] == '8'
            && (header[4] == '7' || header[4] == '9') && header[5] == 'a')
        {
            return "image/gif";
        }
        if (header.Length >= 12
            && header[0] == 'R' && header[1] == 'I' && header[2] == 'F' && header[3] == 'F'
            && header[8] == 'W' && header[9] == 'E' && header[10] == 'B' && header[11] == 'P')
        {
            return "image/webp";
        }
        if (header.Length >= 2 && header[0] == 'B' && header[1] == 'M')
        {
            return "image/bmp";
        }
        return null;
    }

    public static string? SniffFromBase64(ReadOnlySpan<char> base64)
    {
        Span<char> chars = stackalloc char[16];
        var count = 0;
        for (var i = 0; i < base64.Length && count < chars.Length; i++)
        {
            var c = base64[i];
            if (char.IsWhiteSpace(c)) continue;
            chars[count++] = c;
        }

        if (count < 4) return null;

        // Pad short unpadded Base64 inputs when the entire payload fits in the 16-char window.
        var remainder = count % 4;
        if (remainder is 2 or 3 && count + (4 - remainder) <= chars.Length)
        {
            while (count % 4 != 0)
            {
                chars[count++] = '=';
            }
        }
        else
        {
            count -= remainder;
        }

        Span<byte> bytes = stackalloc byte[12];
        if (!Convert.TryFromBase64Chars(chars[..count], bytes, out var written))
        {
            return null;
        }
        return Sniff(bytes[..written]);
    }
}
