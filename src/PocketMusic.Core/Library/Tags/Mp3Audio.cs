using System.Buffers.Binary;
using System.Security.Cryptography;

namespace PocketMusic.Core.Library.Tags;

/// <summary>
/// The audio of an MP3 without its tags: what a rewrite of the tags must leave byte for byte.
/// </summary>
public static class Mp3Audio
{
    private const int V1Size = 128;

    /// <summary>
    /// The SHA-256 of the bytes between the ID3v2 tag at the start and the ID3v1 and APEv2 tags at the end.
    /// </summary>
    /// <param name="stream">
    /// The file, readable and seekable.
    /// </param>
    /// <returns>
    /// The hash in lowercase hex.
    /// </returns>
    public static string Digest(Stream stream)
    {
        var (start, end) = Region(stream);
        stream.Position = start;
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[81920];
        var left = end - start;
        while (left > 0)
        {
            var read = stream.Read(buffer, 0, (int)Math.Min(buffer.Length, left));
            if (read == 0)
            {
                break;
            }

            hash.AppendData(buffer, 0, read);
            left -= read;
        }

        return Convert.ToHexStringLower(hash.GetHashAndReset());
    }

    private static (long Start, long End) Region(Stream stream)
    {
        var length = stream.Length;
        long start = 0;
        var header = new byte[10];
        while (true)
        {
            stream.Position = start;
            if (stream.ReadAtLeast(header, header.Length, throwOnEndOfStream: false) < header.Length
                || header[0] != 'I' || header[1] != 'D' || header[2] != '3')
            {
                break;
            }

            var size = (header[6] & 0x7F) << 21 | (header[7] & 0x7F) << 14 | (header[8] & 0x7F) << 7 | (header[9] & 0x7F);
            var footer = (header[5] & 0x10) != 0 ? 10 : 0;
            start += 10 + size + footer;
        }

        var end = length;
        var tail = new byte[32];
        if (end - start >= V1Size)
        {
            stream.Position = end - V1Size;
            stream.ReadExactly(tail, 0, 3);
            if (tail[0] == 'T' && tail[1] == 'A' && tail[2] == 'G')
            {
                end -= V1Size;
            }
        }

        if (end - start >= 32)
        {
            // An APEv2 footer: "APETAGEX", version, tag size (items and footer), item count, flags; bit 31 of the flags says a header precedes.
            stream.Position = end - 32;
            stream.ReadExactly(tail, 0, 32);
            if (System.Text.Encoding.ASCII.GetString(tail, 0, 8) == "APETAGEX")
            {
                var size = BinaryPrimitives.ReadUInt32LittleEndian(tail.AsSpan(12));
                var flags = BinaryPrimitives.ReadUInt32LittleEndian(tail.AsSpan(20));
                end -= size + ((flags & 0x80000000) != 0 ? 32 : 0);
            }
        }

        return (start, Math.Max(start, end));
    }
}
