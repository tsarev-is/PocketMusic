using System.Buffers.Binary;

namespace PocketMusic.Core.Library.Tags;

/// <summary>
/// Format and size of a cover image.
/// </summary>
/// <param name="Mime">
/// <c>image/jpeg</c>, <c>image/png</c> or <c>image/webp</c>.
/// </param>
/// <param name="Width">
/// Width in pixels.
/// </param>
/// <param name="Height">
/// Height in pixels.
/// </param>
public sealed record ImageInfo(string Mime, int Width, int Height);

/// <summary>
/// Checks that cover bytes are a well-formed JPEG, PNG or WebP and reads their size, without decoding pixels.
/// Images that fail here are treated as broken (<c>LIB-ART-BAD</c>).
/// </summary>
public static class ImageProbe
{
    /// <summary>
    /// Reads the format and size of an image.
    /// </summary>
    /// <param name="data">
    /// Encoded image.
    /// </param>
    /// <returns>
    /// The image's format and size, or <see langword="null"/> when the bytes are not a well-formed JPEG, PNG or WebP.
    /// </returns>
    public static ImageInfo? TryRead(ReadOnlySpan<byte> data)
    {
        if (data.Length >= 24 && data.StartsWith(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A })
            && data.Slice(12, 4).SequenceEqual("IHDR"u8))
        {
            var width = BinaryPrimitives.ReadInt32BigEndian(data[16..]);
            var height = BinaryPrimitives.ReadInt32BigEndian(data[20..]);
            return width > 0 && height > 0 ? new ImageInfo("image/png", width, height) : null;
        }

        if (data.Length >= 4 && data[0] == 0xFF && data[1] == 0xD8)
        {
            return ReadJpeg(data);
        }

        if (data.Length >= 30 && data.StartsWith("RIFF"u8) && data.Slice(8, 4).SequenceEqual("WEBP"u8))
        {
            var chunk = data.Slice(12, 4);
            var contents = data[20..];
            if (chunk.SequenceEqual("VP8X"u8))
                return new("image/webp", 1 + ReadUInt24(contents[4..]), 1 + ReadUInt24(contents[7..]));
            if (chunk.SequenceEqual("VP8L"u8) && contents[0] == 0x2f)
            {
                var size = BinaryPrimitives.ReadUInt32LittleEndian(contents[1..]);
                return new("image/webp", 1 + (int)(size & 0x3fff), 1 + (int)((size >> 14) & 0x3fff));
            }
            if (chunk.SequenceEqual("VP8 "u8) && contents.Slice(3, 3).SequenceEqual(new byte[] { 0x9d, 0x01, 0x2a }))
            {
                var width = BinaryPrimitives.ReadUInt16LittleEndian(contents[6..]) & 0x3fff;
                var height = BinaryPrimitives.ReadUInt16LittleEndian(contents[8..]) & 0x3fff;
                return width > 0 && height > 0 ? new("image/webp", width, height) : null;
            }
        }

        return null;
    }

    private static int ReadUInt24(ReadOnlySpan<byte> bytes) => bytes[0] | bytes[1] << 8 | bytes[2] << 16;

    private static ImageInfo? ReadJpeg(ReadOnlySpan<byte> data)
    {
        var position = 2;
        while (position + 4 <= data.Length)
        {
            if (data[position] != 0xFF)
            {
                return null;
            }

            var marker = data[position + 1];
            if (marker == 0xFF)
            {
                position++;
                continue;
            }

            if (marker is 0xD8 or 0x01 or >= 0xD0 and <= 0xD7)
            {
                position += 2;
                continue;
            }

            if (marker is 0xD9 or 0xDA)
            {
                return null;
            }

            var length = BinaryPrimitives.ReadUInt16BigEndian(data[(position + 2)..]);
            if (length < 2 || position + 2 + length > data.Length)
            {
                return null;
            }

            var isFrame = marker is >= 0xC0 and <= 0xCF and not 0xC4 and not 0xC8 and not 0xCC;
            if (isFrame)
            {
                if (length < 7)
                {
                    return null;
                }

                var height = BinaryPrimitives.ReadUInt16BigEndian(data[(position + 5)..]);
                var width = BinaryPrimitives.ReadUInt16BigEndian(data[(position + 7)..]);
                return width > 0 && height > 0 ? new ImageInfo("image/jpeg", width, height) : null;
            }

            position += 2 + length;
        }

        return null;
    }
}
