using System.Buffers.Binary;
using System.Text;
using PocketMusic.Core.Library.Tags;

namespace PocketMusic.Core.Lyrics;

/// <summary>
/// Reads the lyrics field of a file as it is written, without interpreting it: the USLT frame of ID3v2, the <c>LYRICS</c> and
/// <c>UNSYNCEDLYRICS</c> comments of FLAC and Ogg (Vorbis, Opus), the <c>©lyr</c> atom of MP4. The lyrics reader falls back on it
/// when the tag library takes a text for an LRC and reads no line out of it, so that a broken LRC is kept as a plain text.
/// </summary>
public static class RawLyricsReader
{
    private const int MaxFieldBytes = 4 * 1024 * 1024;

    private static readonly string[] CommentKeys = ["LYRICS", "UNSYNCEDLYRICS", "UNSYNCED LYRICS"];

    /// <summary>
    /// Reads the lyrics field.
    /// </summary>
    /// <param name="stream">
    /// Readable, seekable stream of the file.
    /// </param>
    /// <param name="container">
    /// The container the sniffer found.
    /// </param>
    /// <returns>
    /// The text as written, or <see langword="null"/> when the file has no such field or it cannot be reached.
    /// </returns>
    public static string? Read(Stream stream, ContainerKind? container)
    {
        try
        {
            stream.Position = 0;
            var text = container switch
            {
                ContainerKind.Mp3 => Id3Probe.Probe(stream).UnsynchronizedLyrics,
                ContainerKind.Flac => ReadFlac(stream),
                ContainerKind.Ogg => ReadOgg(stream),
                ContainerKind.Mp4 => ReadMp4(stream, 0, stream.Length, 0),
                _ => null,
            };
            return string.IsNullOrWhiteSpace(text) ? null : text.Trim('\0', ' ', '\r', '\n');
        }
        catch (Exception exception) when (exception is EndOfStreamException or ArgumentException or InvalidDataException or OverflowException)
        {
            // A damaged structure has no field to give.
            return null;
        }
    }

    // FLAC: an optional ID3v2 block, «fLaC», then metadata blocks; block 4 is the Vorbis comment.
    private static string? ReadFlac(Stream stream)
    {
        var head = new byte[10];
        stream.ReadExactly(head, 0, 4);
        if (head.AsSpan(0, 3).SequenceEqual("ID3"u8))
        {
            stream.ReadExactly(head, 4, 6);
            stream.Position = 10 + ((head[6] & 0x7F) << 21 | (head[7] & 0x7F) << 14 | (head[8] & 0x7F) << 7 | (head[9] & 0x7F));
            stream.ReadExactly(head, 0, 4);
        }

        if (!head.AsSpan(0, 4).SequenceEqual("fLaC"u8))
        {
            return null;
        }

        while (true)
        {
            stream.ReadExactly(head, 0, 4);
            var last = (head[0] & 0x80) != 0;
            var type = head[0] & 0x7F;
            var length = head[1] << 16 | head[2] << 8 | head[3];
            if (type == 4)
            {
                var block = new byte[length];
                stream.ReadExactly(block);
                return FromComments(block);
            }

            if (last)
            {
                return null;
            }

            stream.Position += length;
        }
    }

    // Ogg: the second packet of the stream is the comment header («\x03vorbis» or «OpusTags» before the comment block).
    private static string? ReadOgg(Stream stream)
    {
        var header = new byte[27];
        var packet = new MemoryStream();
        var packets = 0;
        while (packets < 2 && stream.Position + header.Length <= stream.Length)
        {
            stream.ReadExactly(header);
            if (!header.AsSpan(0, 4).SequenceEqual("OggS"u8))
            {
                return null;
            }

            var segments = new byte[header[26]];
            stream.ReadExactly(segments);
            foreach (var size in segments)
            {
                if (packets == 1)
                {
                    if (packet.Length + size > MaxFieldBytes)
                    {
                        return null;
                    }

                    var part = new byte[size];
                    stream.ReadExactly(part);
                    packet.Write(part);
                }
                else
                {
                    stream.Position += size;
                }

                if (size < 255)
                {
                    packets++;
                }
            }
        }

        var data = packet.ToArray();
        if (data.AsSpan().StartsWith("OpusTags"u8))
        {
            return FromComments(data.AsSpan(8));
        }

        return data.Length > 7 && data[0] == 3 && data.AsSpan(1, 6).SequenceEqual("vorbis"u8) ? FromComments(data.AsSpan(7)) : null;
    }

    // The comment block: the vendor, the number of comments, then «KEY=value» in UTF-8, each with its length (little-endian).
    private static string? FromComments(ReadOnlySpan<byte> block)
    {
        var position = 4 + (int)BinaryPrimitives.ReadUInt32LittleEndian(block);
        var count = BinaryPrimitives.ReadUInt32LittleEndian(block[position..]);
        position += 4;
        for (var i = 0; i < count && position + 4 <= block.Length; i++)
        {
            var length = (int)BinaryPrimitives.ReadUInt32LittleEndian(block[position..]);
            position += 4;
            if (length < 0 || position + length > block.Length)
            {
                return null;
            }

            var comment = block.Slice(position, length);
            position += length;
            var equals = comment.IndexOf((byte)'=');
            if (equals > 0 && CommentKeys.Contains(Encoding.ASCII.GetString(comment[..equals]).ToUpperInvariant()))
            {
                return Encoding.UTF8.GetString(comment[(equals + 1)..]);
            }
        }

        return null;
    }

    // MP4: moov -> udta -> meta -> ilst -> ©lyr -> data; «meta» has four bytes of version and flags before its children.
    private static string? ReadMp4(Stream stream, long start, long end, int depth)
    {
        string[] path = ["moov", "udta", "meta", "ilst", "©lyr", "data"];
        var header = new byte[16];
        var position = start;
        while (position + 8 <= end)
        {
            stream.Position = position;
            stream.ReadExactly(header, 0, 8);
            long size = BinaryPrimitives.ReadUInt32BigEndian(header);
            var name = Encoding.Latin1.GetString(header, 4, 4);
            var headerLength = 8;
            if (size == 1)
            {
                stream.ReadExactly(header, 8, 8);
                size = (long)BinaryPrimitives.ReadUInt64BigEndian(header.AsSpan(8));
                headerLength = 16;
            }
            else if (size == 0)
            {
                size = end - position;
            }

            if (size < headerLength || position + size > end)
            {
                return null;
            }

            if (name == path[depth])
            {
                var body = position + headerLength;
                var bodyEnd = position + size;
                if (name == "data")
                {
                    // Eight bytes of type and locale, then the text.
                    var length = bodyEnd - body - 8;
                    if (length is <= 0 or > MaxFieldBytes)
                    {
                        return null;
                    }

                    var text = new byte[length];
                    stream.Position = body + 8;
                    stream.ReadExactly(text);
                    return Encoding.UTF8.GetString(text);
                }

                return ReadMp4(stream, name == "meta" ? body + 4 : body, bodyEnd, depth + 1);
            }

            position += size;
        }

        return null;
    }
}
