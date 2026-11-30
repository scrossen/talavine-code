using System.Buffers.Binary;
using System.Security.Cryptography;

namespace SwarmCore.Abstractions.LlmRouting;

/// <summary>Shared bounded native PNG envelope, checksum and dimension policy. Editorial review is separate.</summary>
public static class NativeRasterImagePolicy
{
    public static LlmGeneratedImage InspectPng(byte[] bytes)
    {
        // PNG is the accepted output. Validate its complete chunk envelope, IHDR,
        // IDAT and terminal IEND; reject SVG, truncated headers and pixel bombs.
        ArgumentNullException.ThrowIfNull(bytes);
        if (bytes.Length > 12 * 1024 * 1024) throw new InvalidDataException("PNG exceeds the native raster byte limit.");
        ReadOnlySpan<byte> b = bytes;
        if (b.Length < 57 || !b[..8].SequenceEqual(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 }))
            throw new InvalidDataException("Image output is not a supported complete PNG raster.");
        var offset = 8; var width = 0; var height = 0; var hasData = false; var ended = false;
        while (offset + 12 <= b.Length)
        {
            var length = BinaryPrimitives.ReadUInt32BigEndian(b.Slice(offset, 4));
            if (length > int.MaxValue || (long)offset + 12 + length > b.Length) throw new InvalidDataException("Truncated PNG.");
            var tag = b.Slice(offset + 4, 4); var count = (int)length;
            if (Crc(b.Slice(offset + 4, count + 4)) != BinaryPrimitives.ReadUInt32BigEndian(b.Slice(offset + 8 + count, 4)))
                throw new InvalidDataException("PNG chunk checksum is invalid.");
            if (offset == 8)
            {
                if (!tag.SequenceEqual("IHDR"u8) || count != 13) throw new InvalidDataException("PNG lacks IHDR.");
                width = BinaryPrimitives.ReadInt32BigEndian(b.Slice(offset + 8, 4));
                height = BinaryPrimitives.ReadInt32BigEndian(b.Slice(offset + 12, 4));
                if (width <= 0 || height <= 0 || width > 16384 || height > 16384 || (long)width * height > 64_000_000)
                    throw new InvalidDataException("PNG dimensions exceed the native raster limit.");
            }
            if (tag.SequenceEqual("IDAT"u8) && count > 0) hasData = true;
            offset += count + 12;
            if (tag.SequenceEqual("IEND"u8)) { if (count != 0 || offset != b.Length) throw new InvalidDataException("Invalid PNG end."); ended = true; break; }
        }
        if (!hasData || !ended) throw new InvalidDataException("PNG output is incomplete.");
        return new(bytes, "image/png", width, height, Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant());
    }

    private static uint Crc(ReadOnlySpan<byte> data)
    {
        var crc = uint.MaxValue;
        foreach (var value in data)
        {
            crc ^= value;
            for (var bit = 0; bit < 8; bit++) crc = (crc >> 1) ^ ((crc & 1) == 1 ? 0xedb88320u : 0);
        }
        return ~crc;
    }
}
