using System.Buffers.Binary;

namespace Octopus.App.Files;

/// <summary>Header-only image format and pixel-dimension probe for PNG, JPEG, GIF, WebP, BMP, and ICO.</summary>
internal sealed record AwImageHeaderInfo(string FormatName, int Width, int Height);

internal static class AwImageProbe
{
    public static AwImageHeaderInfo? TryRead(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length >= 8
            && bytes[0] == 0x89 && bytes[1] == (byte)'P' && bytes[2] == (byte)'N' && bytes[3] == (byte)'G'
            && bytes[4] == 0x0D && bytes[5] == 0x0A && bytes[6] == 0x1A && bytes[7] == 0x0A)
        {
            return ReadPng(bytes) is { } size ? new AwImageHeaderInfo("PNG", size.Width, size.Height) : null;
        }

        if (bytes.Length >= 3 && bytes[0] == 0xFF && bytes[1] == 0xD8 && bytes[2] == 0xFF)
        {
            return ReadJpeg(bytes) is { } size ? new AwImageHeaderInfo("JPEG", size.Width, size.Height) : null;
        }

        if (bytes.Length >= 10
            && bytes[0] == (byte)'G' && bytes[1] == (byte)'I' && bytes[2] == (byte)'F'
            && bytes[3] == (byte)'8' && (bytes[4] == (byte)'7' || bytes[4] == (byte)'9') && bytes[5] == (byte)'a')
        {
            var width = BinaryPrimitives.ReadUInt16LittleEndian(bytes[6..]);
            var height = BinaryPrimitives.ReadUInt16LittleEndian(bytes[8..]);
            return width > 0 && height > 0 ? new AwImageHeaderInfo("GIF", width, height) : null;
        }

        if (bytes.Length >= 12
            && bytes[0] == (byte)'R' && bytes[1] == (byte)'I' && bytes[2] == (byte)'F' && bytes[3] == (byte)'F'
            && bytes[8] == (byte)'W' && bytes[9] == (byte)'E' && bytes[10] == (byte)'B' && bytes[11] == (byte)'P')
        {
            return ReadWebP(bytes) is { } size ? new AwImageHeaderInfo("WebP", size.Width, size.Height) : null;
        }

        if (bytes.Length >= 18
            && bytes[0] == (byte)'B' && bytes[1] == (byte)'M'
            && BinaryPrimitives.ReadUInt32LittleEndian(bytes[14..]) is 12 or 40 or 52 or 56 or 64 or 108 or 124)
        {
            return ReadBmp(bytes) is { } size ? new AwImageHeaderInfo("BMP", size.Width, size.Height) : null;
        }

        if (bytes.Length >= 6 && bytes[0] == 0 && bytes[1] == 0 && bytes[2] == 1 && bytes[3] == 0
            && bytes[5] == 0 && bytes[4] is >= 1 and <= 64)
        {
            return ReadIco(bytes) is { } size ? new AwImageHeaderInfo("ICO", size.Width, size.Height) : null;
        }

        return null;
    }

    public static AwImageHeaderInfo? TryReadFile(string path, out long fileSizeBytes)
    {
        fileSizeBytes = 0;
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
        {
            return null;
        }

        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            fileSizeBytes = stream.Length;
            var toRead = (int)Math.Min(stream.Length, 65_536);
            if (toRead <= 0)
            {
                return null;
            }

            var buffer = new byte[toRead];
            var read = stream.ReadAtLeast(buffer, toRead, throwOnEndOfStream: false);
            return TryRead(buffer.AsSpan(0, read));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return null;
        }
    }

    private static (int Width, int Height)? ReadPng(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length < 24)
        {
            return null;
        }

        var w = BinaryPrimitives.ReadUInt32BigEndian(bytes[16..]);
        var h = BinaryPrimitives.ReadUInt32BigEndian(bytes[20..]);
        return w is > 0 and <= int.MaxValue && h is > 0 and <= int.MaxValue ? ((int)w, (int)h) : null;
    }

    private static (int Width, int Height)? ReadBmp(ReadOnlySpan<byte> bytes)
    {
        var dib = BinaryPrimitives.ReadUInt32LittleEndian(bytes[14..]);
        if (dib == 12)
        {
            if (bytes.Length < 22)
            {
                return null;
            }

            var w12 = BinaryPrimitives.ReadUInt16LittleEndian(bytes[18..]);
            var h12 = BinaryPrimitives.ReadUInt16LittleEndian(bytes[20..]);
            return w12 > 0 && h12 > 0 ? (w12, h12) : null;
        }

        if (bytes.Length < 26)
        {
            return null;
        }

        var w = BinaryPrimitives.ReadInt32LittleEndian(bytes[18..]);
        var h = BinaryPrimitives.ReadInt32LittleEndian(bytes[22..]);
        var absW = w == int.MinValue ? 0 : Math.Abs(w);
        var absH = h == int.MinValue ? 0 : Math.Abs(h);
        return absW > 0 && absH > 0 ? (absW, absH) : null;
    }

    private static (int Width, int Height)? ReadWebP(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length < 30)
        {
            return null;
        }

        if (bytes[12] == (byte)'V' && bytes[13] == (byte)'P' && bytes[14] == (byte)'8' && bytes[15] == (byte)' ')
        {
            var w = BinaryPrimitives.ReadUInt16LittleEndian(bytes[26..]) & 0x3FFF;
            var h = BinaryPrimitives.ReadUInt16LittleEndian(bytes[28..]) & 0x3FFF;
            return w > 0 && h > 0 ? (w, h) : null;
        }

        if (bytes[12] == (byte)'V' && bytes[13] == (byte)'P' && bytes[14] == (byte)'8' && bytes[15] == (byte)'L' && bytes[20] == 0x2F)
        {
            var bits = BinaryPrimitives.ReadUInt32LittleEndian(bytes[21..]);
            var w = (int)(bits & 0x3FFF) + 1;
            var h = (int)((bits >> 14) & 0x3FFF) + 1;
            return w > 0 && h > 0 ? (w, h) : null;
        }

        if (bytes[12] == (byte)'V' && bytes[13] == (byte)'P' && bytes[14] == (byte)'8' && bytes[15] == (byte)'X')
        {
            var w = (bytes[24] | (bytes[25] << 8) | (bytes[26] << 16)) + 1;
            var h = (bytes[27] | (bytes[28] << 8) | (bytes[29] << 16)) + 1;
            return w > 0 && h > 0 ? (w, h) : null;
        }

        return null;
    }

    private static (int Width, int Height)? ReadJpeg(ReadOnlySpan<byte> bytes)
    {
        var i = 2;
        while (i + 9 < bytes.Length)
        {
            if (bytes[i] != 0xFF)
            {
                i++;
                continue;
            }

            var marker = bytes[i + 1];
            if (marker == 0xFF)
            {
                i++;
                continue;
            }

            if (marker is 0xD8 or 0x01 or (>= 0xD0 and <= 0xD7))
            {
                i += 2;
                continue;
            }

            if (marker is >= 0xC0 and <= 0xCF and not (0xC4 or 0xC8 or 0xCC))
            {
                var h = BinaryPrimitives.ReadUInt16BigEndian(bytes[(i + 5)..]);
                var w = BinaryPrimitives.ReadUInt16BigEndian(bytes[(i + 7)..]);
                return w > 0 && h > 0 ? (w, h) : null;
            }

            var segmentLength = BinaryPrimitives.ReadUInt16BigEndian(bytes[(i + 2)..]);
            if (segmentLength < 2)
            {
                return null;
            }

            i += 2 + segmentLength;
        }

        return null;
    }

    private static (int Width, int Height)? ReadIco(ReadOnlySpan<byte> bytes)
    {
        var count = (int)bytes[4];
        var width = 0;
        var height = 0;
        for (var n = 0; n < count && 6 + ((n + 1) * 16) <= bytes.Length; n++)
        {
            var entry = bytes[(6 + (n * 16))..];
            width = Math.Max(width, entry[0] == 0 ? 256 : entry[0]);
            height = Math.Max(height, entry[1] == 0 ? 256 : entry[1]);
        }

        return width > 0 && height > 0 ? (width, height) : null;
    }
}
