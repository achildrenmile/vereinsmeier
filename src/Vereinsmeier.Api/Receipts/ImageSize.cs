using System.Buffers.Binary;
using Vereinsmeier.Api.Documents;

namespace Vereinsmeier.Api.Receipts;

/// <summary>Width and height from the header of a JPEG or PNG, without decoding the picture.</summary>
public static class ImageSize
{
    /// <summary>Number of pixels, or null if the header cannot be read.</summary>
    public static long? Pixels(ReadOnlySpan<byte> b)
    {
        if (DocumentBranding.IsPng(b))
        {
            if (b.Length < 24 || !b[12..16].SequenceEqual("IHDR"u8)) return null;
            long width = BinaryPrimitives.ReadUInt32BigEndian(b[16..]), height = BinaryPrimitives.ReadUInt32BigEndian(b[20..]);
            return width > int.MaxValue || height > int.MaxValue ? null : width * height; // PNG allows 31 bits
        }
        if (!DocumentBranding.IsJpeg(b)) return null;
        for (var i = 2; i + 9 <= b.Length;)
        {
            if (b[i] != 0xFF) return null;
            var marker = b[i + 1];
            if (marker == 0xFF) { i++; continue; } // fill byte
            if (marker is 0x01 or (>= 0xD0 and <= 0xD7)) { i += 2; continue; } // no length
            if (marker is 0xD9 or 0xDA) return null; // picture data before any size
            // SOF0 to SOF15, without DHT, JPG and DAC
            if (marker is >= 0xC0 and <= 0xCF and not (0xC4 or 0xC8 or 0xCC))
                return (long)BinaryPrimitives.ReadUInt16BigEndian(b[(i + 5)..]) * BinaryPrimitives.ReadUInt16BigEndian(b[(i + 7)..]);
            i += 2 + Math.Max(2, (int)BinaryPrimitives.ReadUInt16BigEndian(b[(i + 2)..]));
        }
        return null;
    }
}
