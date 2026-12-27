using System.Buffers;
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
    /// The SHA-256 of the bytes between the ID3v2 tag at the start and the ID3v1, APEv2 and Lyrics3 tags at the end.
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
        var buffer = ArrayPool<byte>.Shared.Rent(81920);
        try
        {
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
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }

        return Convert.ToHexStringLower(hash.GetHashAndReset());
    }

    internal static (long Start, long End) Region(Stream stream)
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
            var footer = header[3] == 4 && (header[5] & 0x10) != 0 ? 10 : 0;
            start += 10 + size + footer;
        }

        var end = length;
        var tail = new byte[32];
        while (end - start >= 15)
        {
            if (end - start >= V1Size)
            {
                stream.Position = end - V1Size;
                stream.ReadExactly(tail, 0, 3);
                if (tail.AsSpan(0, 3).SequenceEqual("TAG"u8))
                {
                    end -= V1Size;
                    continue;
                }
            }

            if (end - start >= 32)
            {
                stream.Position = end - 32;
                stream.ReadExactly(tail);
                if (tail.AsSpan(0, 8).SequenceEqual("APETAGEX"u8))
                {
                    long size = BinaryPrimitives.ReadUInt32LittleEndian(tail.AsSpan(12));
                    if (size < 32) break;
                    if ((tail[23] & 0x80) != 0) size += 32;
                    if (size > end - start) break;
                    end -= size;
                    continue;
                }
            }

            stream.Position = end - 15;
            stream.ReadExactly(tail, 0, 15);
            if (tail.AsSpan(6, 9).SequenceEqual("LYRICS200"u8)
                && System.Buffers.Text.Utf8Parser.TryParse(tail.AsSpan(0, 6), out uint lyrics, out var digits)
                && digits == 6 && lyrics + 15 <= end - start)
            {
                end -= lyrics + 15;
                continue;
            }

            if (tail.AsSpan(6, 9).SequenceEqual("LYRICSEND"u8))
            {
                var block = new byte[Math.Min(5100, end - start)];
                stream.Position = end - block.Length;
                stream.ReadExactly(block);
                var index = block.AsSpan().LastIndexOf("LYRICSBEGIN"u8);
                if (index >= 0) end -= block.Length - index;
            }
            break;
        }

        return (start, Math.Max(start, end));
    }
}
