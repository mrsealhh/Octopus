using System.Buffers;
using System.Buffers.Binary;
using System.IO.Compression;
using Octopus.Remote.Security;
using Octopus.Remote.Transport;

namespace Octopus.Remote.Protocol;

/// <summary>Compression algorithms supported by protocol v2 frame payloads.</summary>
public enum FrameCompressionKind : byte
{
    None = 0,
    Deflate = 1,
    Brotli = 2,
    Zstandard = 3,
}

/// <summary>
/// Adaptive frame payload compression and pooled frame assembly (design/remote/传输协议v2与多传输优化.md §3.3, §3.4).
/// Compressed payload wire format: <c>[u8 kind][u32 uncompressedLength (LE)][compressedBytes...]</c>.
/// </summary>
public static class FrameCodec
{
    public const int DefaultThreshold = 1024;
    /// <summary>
    /// The largest payload a compressed frame may carry once decompressed (16 MiB): what this build accepts and offers in
    /// <see cref="TransportNegotiation.MaxPayloadBytes"/>. The compressed frame itself still has to fit in one
    /// secure-channel message (<see cref="SecureChannel.MaxMessageLength"/>).
    /// </summary>
    public const int MaxDecompressedLength = 16 * 1024 * 1024;
    private const int HeaderBytes = 5; // 1 byte kind + 4 bytes uncompressed length
    private const int MinSavingsBytes = 32;

    public static FrameCompressionKind ParseKind(string? name) =>
        string.Equals(name, CompressionAlgorithms.Zstandard, StringComparison.OrdinalIgnoreCase) ? FrameCompressionKind.Zstandard
        : string.Equals(name, CompressionAlgorithms.Brotli, StringComparison.OrdinalIgnoreCase) ? FrameCompressionKind.Brotli
        : string.Equals(name, CompressionAlgorithms.Deflate, StringComparison.OrdinalIgnoreCase) ? FrameCompressionKind.Deflate
        : FrameCompressionKind.None;

    public static string? NameOf(FrameCompressionKind kind) => kind switch
    {
        FrameCompressionKind.Zstandard => CompressionAlgorithms.Zstandard,
        FrameCompressionKind.Brotli => CompressionAlgorithms.Brotli,
        FrameCompressionKind.Deflate => CompressionAlgorithms.Deflate,
        _ => null,
    };

    /// <summary>
    /// Packs a frame header and payload into a rented buffer from <see cref="ArrayPool{T}.Shared"/>, optionally compressing
    /// the payload when <paramref name="compression"/> is enabled and compressing saves at least <see cref="MinSavingsBytes"/>.
    /// The caller must return the rented array to <see cref="ArrayPool{T}.Shared"/>. A frame that cannot fit in one
    /// secure-channel message comes back raw and oversized; <see cref="TryPackPooled"/> refuses it instead.
    /// </summary>
    public static (byte[] Buffer, int Length) PackPooled(
        FrameHeader header,
        ReadOnlySpan<byte> payload,
        FrameCompressionKind compression = FrameCompressionKind.None,
        int threshold = DefaultThreshold)
    {
        if (TryCompressPooled(header, payload, compression, threshold, SecureChannel.MaxMessageLength, 0, 0, out var compressed, out var compressedLength))
        {
            return (compressed, compressedLength);
        }
        return PackRaw(header, payload, 0, 0);
    }

    /// <summary>
    /// Packs a frame like <see cref="PackPooled"/>, compressing only payloads of at most <paramref name="maxUncompressedLength"/>
    /// bytes (what the receiver accepts after decompression, <see cref="TransportNegotiation.MaxPayloadBytes"/>). Returns
    /// false, with nothing rented, when the frame fits in one secure-channel message neither raw nor compressed.
    /// </summary>
    public static bool TryPackPooled(
        FrameHeader header,
        ReadOnlySpan<byte> payload,
        FrameCompressionKind compression,
        int threshold,
        int maxUncompressedLength,
        out byte[] buffer,
        out int length) =>
        TryPackPooledWithEnvelope(header, payload, compression, threshold, maxUncompressedLength, 0, 0, out buffer, out length, out _);

    /// <summary>
    /// Packs a frame starting at <paramref name="prefixBytes"/> inside a rented buffer with at least <paramref name="suffixBytes"/>
    /// of trailing room so <see cref="SecureChannel.SendInPlaceAsync"/> and <see cref="FramedStreamTransport"/> can encrypt
    /// and frame in-place without renting or copying into intermediate buffers.
    /// </summary>
    internal static bool TryPackPooledWithEnvelope(
        FrameHeader header,
        ReadOnlySpan<byte> payload,
        FrameCompressionKind compression,
        int threshold,
        int maxUncompressedLength,
        int prefixBytes,
        int suffixBytes,
        out byte[] buffer,
        out int length,
        out bool compressed)
    {
        if (TryCompressPooled(header, payload, compression, threshold, maxUncompressedLength, prefixBytes, suffixBytes, out buffer, out length))
        {
            compressed = true;
            return true;
        }
        compressed = false;
        if (FrameHeader.Length + payload.Length > SecureChannel.MaxMessageLength)
        {
            buffer = [];
            length = 0;
            return false;
        }
        (buffer, length) = PackRaw(header, payload, prefixBytes, suffixBytes);
        return true;
    }

    private static bool TryCompressPooled(
        FrameHeader header,
        ReadOnlySpan<byte> payload,
        FrameCompressionKind compression,
        int threshold,
        int maxUncompressedLength,
        int prefixBytes,
        int suffixBytes,
        out byte[] buffer,
        out int length)
    {
        buffer = [];
        length = 0;
        var shouldCompress = compression != FrameCompressionKind.None
            && payload.Length >= Math.Max(64, threshold)
            && payload.Length <= Math.Min(maxUncompressedLength, MaxDecompressedLength)
            && !header.Flags.HasFlag(FrameFlags.Compressed)
            && header.Type is FrameType.Request or FrameType.Response or FrameType.Notification
                or FrameType.Snapshot or FrameType.Output or FrameType.StreamData;
        if (!shouldCompress) return false;

        // Worth sending only when it saves bytes and the result still fits in one secure-channel message.
        var room = Math.Min(payload.Length - HeaderBytes - MinSavingsBytes, SecureChannel.MaxMessageLength - FrameHeader.Length - HeaderBytes);
        if (room <= 0) return false;
        var candidate = ArrayPool<byte>.Shared.Rent(prefixBytes + FrameHeader.Length + HeaderBytes + room + suffixBytes);
        if (!TryCompress(compression, payload, candidate.AsSpan(prefixBytes + FrameHeader.Length + HeaderBytes, room), out var written))
        {
            ArrayPool<byte>.Shared.Return(candidate);
            return false;
        }

        var compressedHeader = header with { Flags = header.Flags | FrameFlags.Compressed };
        compressedHeader.Write(candidate.AsSpan(prefixBytes));
        candidate[prefixBytes + FrameHeader.Length] = (byte)compression;
        BinaryPrimitives.WriteUInt32LittleEndian(candidate.AsSpan(prefixBytes + FrameHeader.Length + 1, 4), (uint)payload.Length);
        buffer = candidate;
        length = FrameHeader.Length + HeaderBytes + written;
        return true;
    }

    private static (byte[] Buffer, int Length) PackRaw(FrameHeader header, ReadOnlySpan<byte> payload, int prefixBytes, int suffixBytes)
    {
        var total = FrameHeader.Length + payload.Length;
        var buffer = ArrayPool<byte>.Shared.Rent(prefixBytes + total + suffixBytes);
        header.Write(buffer.AsSpan(prefixBytes));
        payload.CopyTo(buffer.AsSpan(prefixBytes + FrameHeader.Length));
        return (buffer, total);
    }

    /// <summary>
    /// Decompresses a payload marked with <see cref="FrameFlags.Compressed"/>. Throws <see cref="IOException"/> when the
    /// header is malformed, the declared length exceeds <paramref name="maxLength"/>, or decompression fails.
    /// </summary>
    /// <remarks>
    /// The limit is deliberately the generous <see cref="MaxDecompressedLength"/> rather than what this side advertised:
    /// earlier builds compress any payload whose result fits in one secure-channel message, so their answers of a few
    /// megabytes arrive here too.
    /// </remarks>
    public static byte[] Decompress(ReadOnlySpan<byte> payload, int maxLength = MaxDecompressedLength)
    {
        var (kind, uncompressedLength) = ParseCompressedHeader(payload, maxLength);
        if (uncompressedLength == 0) return [];
        var output = new byte[uncompressedLength];
        DecompressCore(kind, payload[HeaderBytes..], output);
        return output;
    }

    /// <summary>
    /// Decompresses a payload marked with <see cref="FrameFlags.Compressed"/> into a pooled <see cref="RentedBuffer"/>.
    /// Throws <see cref="IOException"/> when the header is malformed, the declared length exceeds <paramref name="maxLength"/>,
    /// or decompression fails.
    /// </summary>
    public static RentedBuffer DecompressPooled(ReadOnlySpan<byte> payload, int maxLength = MaxDecompressedLength)
    {
        var (kind, uncompressedLength) = ParseCompressedHeader(payload, maxLength);
        if (uncompressedLength == 0) return RentedBuffer.Empty;
        var output = RentedBuffer.Rent(uncompressedLength);
        try
        {
            DecompressCore(kind, payload[HeaderBytes..], output.Span);
            return output.Take(0, uncompressedLength);
        }
        finally
        {
            output.Dispose();
        }
    }

    private static (FrameCompressionKind Kind, int UncompressedLength) ParseCompressedHeader(ReadOnlySpan<byte> payload, int maxLength)
    {
        if (payload.Length < HeaderBytes) throw new IOException("A compressed frame payload is too short.");
        var kind = (FrameCompressionKind)payload[0];
        var uncompressedLength = BinaryPrimitives.ReadUInt32LittleEndian(payload.Slice(1, 4));
        if (uncompressedLength > (uint)maxLength)
        {
            throw new IOException($"A compressed frame declares {uncompressedLength} bytes, exceeding the {maxLength} limit.");
        }
        return (kind, (int)uncompressedLength);
    }

    private static void DecompressCore(FrameCompressionKind kind, ReadOnlySpan<byte> compressed, Span<byte> output)
    {
        switch (kind)
        {
            case FrameCompressionKind.Zstandard:
                if (!ZstandardDecoder.TryDecompress(compressed, output, out var zstdWritten) || zstdWritten != output.Length)
                {
                    throw new IOException("A Zstandard-compressed frame failed to decompress.");
                }
                return;

            case FrameCompressionKind.Brotli:
                if (!BrotliDecoder.TryDecompress(compressed, output, out var brotliWritten) || brotliWritten != output.Length)
                {
                    throw new IOException("A Brotli-compressed frame failed to decompress.");
                }
                return;

            case FrameCompressionKind.Deflate:
            {
                var rented = ArrayPool<byte>.Shared.Rent(compressed.Length);
                try
                {
                    compressed.CopyTo(rented);
                    using var input = new MemoryStream(rented, 0, compressed.Length, writable: false);
                    using var deflate = new DeflateStream(input, CompressionMode.Decompress);
                    deflate.ReadExactly(output);
                    if (deflate.ReadByte() != -1) throw new IOException("A Deflate-compressed frame has trailing data.");
                    return;
                }
                catch (Exception e) when (e is InvalidDataException or EndOfStreamException)
                {
                    throw new IOException("A Deflate-compressed frame failed to decompress.", e);
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(rented);
                }
            }

            default:
                throw new IOException($"Unknown frame compression algorithm {(byte)kind}.");
        }
    }

    private static bool TryCompress(FrameCompressionKind kind, ReadOnlySpan<byte> source, Span<byte> destination, out int bytesWritten)
    {
        bytesWritten = 0;
        if (destination.IsEmpty) return false;
        switch (kind)
        {
            case FrameCompressionKind.Zstandard:
                // Level 3 with 1 MiB window gives 3-5x faster real-time compression than Brotli q4 at comparable ratio.
                return ZstandardEncoder.TryCompress(source, destination, out bytesWritten, quality: 3, windowLog2: 20);

            case FrameCompressionKind.Brotli:
                // Quality 4 with window 20 gives fast, low-memory compression suitable for real-time terminal and JSON streams.
                return BrotliEncoder.TryCompress(source, destination, out bytesWritten, quality: 4, window: 20);

            case FrameCompressionKind.Deflate:
                using (var buffer = new MemoryStream(destination.Length))
                {
                    using (var deflate = new DeflateStream(buffer, CompressionLevel.Fastest, leaveOpen: true))
                    {
                        deflate.Write(source);
                    }
                    if (buffer.Length > destination.Length) return false;
                    bytesWritten = (int)buffer.Length;
                    buffer.GetBuffer().AsSpan(0, bytesWritten).CopyTo(destination);
                    return true;
                }

            default:
                return false;
        }
    }
}
