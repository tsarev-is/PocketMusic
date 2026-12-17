using System.Buffers.Binary;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using PocketMusic.Core.Library.Tags;

namespace PocketMusic.Core.Metadata.Enrichment;

/// <summary>
/// What a music file consists of, read from its bytes without the library that writes the tags: the sound and every field of the tags. A file whose
/// structure is not plain has no content here, and then nothing is said about it.
/// </summary>
/// <param name="Sound">
/// SHA-256 of everything the player needs: the frames with the parameters of the codec, independent of where the tags move them.
/// </param>
/// <param name="Fields">
/// The fields of the tags, pictures included, in their order. Text is decoded, everything else is a hash.
/// </param>
internal sealed record AudioContent(string Sound, IReadOnlyList<TagField> Fields)
{
    private const int MaxTag = 64 * 1024 * 1024;

    /// <summary>
    /// Reads a file.
    /// </summary>
    /// <param name="stream">
    /// The file.
    /// </param>
    /// <param name="container">
    /// Its container.
    /// </param>
    /// <returns>
    /// Its content, or <see langword="null"/> when the file has a part this reader does not know.
    /// </returns>
    public static AudioContent? Read(Stream stream, ContainerKind? container)
    {
        try
        {
            return container switch
            {
                ContainerKind.Mp3 => ReadMp3(stream),
                ContainerKind.Flac => ReadFlac(stream),
                ContainerKind.Ogg => ReadOgg(stream),
                ContainerKind.Mp4 => ReadMp4(stream),
                _ => null,
            };
        }
        catch (Exception exception) when (exception is NotPlainException or EndOfStreamException or ArgumentException or FormatException or OverflowException or IndexOutOfRangeException or InvalidOperationException)
        {
            return null;
        }
    }

    private sealed class NotPlainException : Exception;

    private static byte[] ReadAt(Stream stream, long position, long count)
    {
        if (count is < 0 or > MaxTag || position < 0 || position + count > stream.Length)
        {
            throw new NotPlainException();
        }

        stream.Position = position;
        var bytes = new byte[count];
        stream.ReadExactly(bytes);
        return bytes;
    }

    private static void Hash(IncrementalHash hash, Stream stream, long from, long to)
    {
        stream.Position = from;
        var buffer = new byte[128 * 1024];
        for (var left = to - from; left > 0;)
        {
            var read = stream.Read(buffer, 0, (int)Math.Min(left, buffer.Length));
            if (read == 0)
            {
                throw new EndOfStreamException();
            }

            hash.AppendData(buffer, 0, read);
            left -= read;
        }
    }

    private static void Append(IncrementalHash hash, string text) => hash.AppendData(Encoding.UTF8.GetBytes(text + "\n"));

    private static string Name(IncrementalHash hash) => Convert.ToHexStringLower(hash.GetHashAndReset());

    private static string Name(ReadOnlySpan<byte> bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));

    private static TagField Picture(int type, string? description, ReadOnlySpan<byte> picture) => new(TagField.Picture, $"{type}|{description}|{Name(picture)}");

    // «3/12»: the number and the total are two fields, however the program spells them.
    private static IEnumerable<TagField> Pair(string number, string total, string value)
    {
        var parts = value.Split('/', 2);
        foreach (var (key, part) in parts.Zip([number, total], (part, key) => (key, part.Trim())))
        {
            if (Number(part) is { Length: > 0 } text)
            {
                yield return new TagField(key, text);
            }
        }
    }

    private static string Number(string value) =>
        !int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var number) ? value : number == 0 ? "" : number.ToString(CultureInfo.InvariantCulture);

    // MP3

    private static AudioContent ReadMp3(Stream stream)
    {
        var fields = new List<TagField>();
        var start = ReadId3(stream, fields);
        var end = stream.Length;
        if (end - start >= 128 && ReadAt(stream, end - 128, 128) is var last && last.AsSpan(0, 3).SequenceEqual("TAG"u8))
        {
            end -= 128;
            fields.Add(new TagField("v1:title", Short(last.AsSpan(3, 30))));
            fields.Add(new TagField("v1:artist", Short(last.AsSpan(33, 30))));
            fields.Add(new TagField("v1:album", Short(last.AsSpan(63, 30))));
            fields.Add(new TagField("v1:date", Short(last.AsSpan(93, 4))));
            var numbered = last[125] == 0 && last[126] != 0;
            fields.Add(new TagField("v1:comment", Short(last.AsSpan(97, 28))));
            fields.Add(new TagField("v1:track", numbered ? last[126].ToString(CultureInfo.InvariantCulture) : ""));
            fields.Add(new TagField("v1:genre", last[127].ToString(CultureInfo.InvariantCulture)));
        }

        if (end - start >= 227 && ReadAt(stream, end - 227, 4).AsSpan().SequenceEqual("TAG+"u8))
        {
            end -= 227;
            fields.Add(new TagField("v1:extended", Name(ReadAt(stream, end, 227))));
        }

        if (end - start >= 32 && ReadAt(stream, end - 32, 32) is var footer && footer.AsSpan(0, 8).SequenceEqual("APETAGEX"u8))
        {
            var size = BinaryPrimitives.ReadUInt32LittleEndian(footer.AsSpan(12)) + ((BinaryPrimitives.ReadUInt32LittleEndian(footer.AsSpan(20)) & 0x80000000) != 0 ? 32L : 0);
            if (size > end - start)
            {
                throw new NotPlainException();
            }

            end -= size;
            fields.Add(new TagField("ape", Name(ReadAt(stream, end, size))));
        }

        if (end - start >= 15 && ReadAt(stream, end - 9, 9).AsSpan().SequenceEqual("LYRICS200"u8))
        {
            throw new NotPlainException();
        }

        if (end <= start)
        {
            throw new NotPlainException();
        }

        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        Hash(hash, stream, start, end);
        return new AudioContent(Name(hash), fields);
    }

    private static string Short(ReadOnlySpan<byte> text) => Encoding.Latin1.GetString(text).TrimEnd('\0', ' ');

    private static int Syncsafe(ReadOnlySpan<byte> bytes) => (bytes[0] & 0x80) + (bytes[1] & 0x80) + (bytes[2] & 0x80) + (bytes[3] & 0x80) != 0
        ? throw new NotPlainException() : (bytes[0] << 21) | (bytes[1] << 14) | (bytes[2] << 7) | bytes[3];

    private static byte[] WithoutUnsynchronisation(ReadOnlySpan<byte> bytes)
    {
        var clean = new List<byte>(bytes.Length);
        for (var i = 0; i < bytes.Length; i++)
        {
            clean.Add(bytes[i]);
            if (bytes[i] == 0xFF && i + 1 < bytes.Length && bytes[i + 1] == 0)
            {
                i++;
            }
        }

        return [.. clean];
    }

    // The end of the tag at the beginning of the file.
    private static long ReadId3(Stream stream, List<TagField> fields)
    {
        if (stream.Length < 10 || ReadAt(stream, 0, 10) is var header && !header.AsSpan(0, 3).SequenceEqual("ID3"u8))
        {
            return 0;
        }

        var (version, flags) = (header[3], header[5]);
        if (version is not (3 or 4) || (flags & 0x40) != 0)
        {
            throw new NotPlainException();
        }

        var size = Syncsafe(header.AsSpan(6));
        var tag = ReadAt(stream, 10, size);
        var unsynchronised = (flags & 0x80) != 0;
        if (version == 3 && unsynchronised)
        {
            tag = WithoutUnsynchronisation(tag);
        }

        string? year = null, day = null, time = null;
        var at = 0;
        while (at + 10 <= tag.Length && tag[at] != 0)
        {
            var id = Encoding.ASCII.GetString(tag, at, 4);
            if (!id.All(c => char.IsAsciiLetterUpper(c) || char.IsAsciiDigit(c)))
            {
                throw new NotPlainException();
            }

            var length = version == 4 ? Syncsafe(tag.AsSpan(at + 4)) : checked((int)BinaryPrimitives.ReadUInt32BigEndian(tag.AsSpan(at + 4)));
            var frameFlags = tag[at + 9];
            at += 10;
            if (length > tag.Length - at || (frameFlags & (version == 4 ? 0x4C : 0xE0)) != 0)
            {
                throw new NotPlainException();
            }

            var body = tag.AsSpan(at, length);
            at += length;
            if (version == 4)
            {
                if ((frameFlags & 0x01) != 0)
                {
                    body = body[4..];
                }

                if (unsynchronised || (frameFlags & 0x02) != 0)
                {
                    body = WithoutUnsynchronisation(body);
                }
            }

            switch (id)
            {
                case "TYER":
                    year = Text(body).Single();
                    break;
                case "TDAT":
                    day = Text(body).Single();
                    break;
                case "TIME":
                    time = Text(body).Single();
                    break;
                default:
                    AddFrame(fields, id, body);
                    break;
            }
        }

        if (tag.AsSpan(Math.Min(at, tag.Length)).ContainsAnyExcept((byte)0))
        {
            throw new NotPlainException();
        }

        if (year is not null || day is not null || time is not null)
        {
            var date = day is { Length: 4 } ? $"{year}-{day[2..]}-{day[..2]}" : year + day;
            fields.Add(new TagField("date", time is { Length: 4 } ? $"{date}T{time[..2]}:{time[2..]}" : date + time));
        }

        var end = 10L + size + (version == 4 && (flags & 0x10) != 0 ? 10 : 0);
        return end;
    }

    private static void AddFrame(List<TagField> fields, string id, ReadOnlySpan<byte> body)
    {
        switch (id)
        {
            case "TXXX":
            {
                var (description, rest) = Terminated(body[0], body[1..]);
                fields.Add(new TagField("x:" + TagReader.NormalizeKey(description), Joined(Decode(body[0], rest))) { Raw = description });
                break;
            }

            case "TRCK":
                fields.AddRange(Pair("track", "trackTotal", Joined(Text(body))));
                break;
            case "TPOS":
                fields.AddRange(Pair("disc", "discTotal", Joined(Text(body))));
                break;
            case "APIC":
            {
                var mime = body[1..].IndexOf((byte)0);
                var type = body[mime + 2];
                var (description, picture) = Terminated(body[0], body[(mime + 3)..]);
                fields.Add(Picture(type, description, picture));
                break;
            }

            case "COMM" or "USLT":
            {
                var (description, rest) = Terminated(body[0], body[4..]);
                var text = Joined(Decode(body[0], rest));
                fields.Add(new TagField(id == "USLT" ? "lyrics" : description.Length == 0 ? "comment" : "comment:" + description, id == "USLT" ? description + "|" + text : text));
                break;
            }

            case "WXXX":
            {
                var (description, rest) = Terminated(body[0], body[1..]);
                fields.Add(new TagField("WXXX:" + description, Encoding.Latin1.GetString(rest).TrimEnd('\0')));
                break;
            }

            case ['T', ..]:
                fields.Add(new TagField(id switch
                {
                    "TIT2" => "title", "TPE1" => "artist", "TALB" => "album", "TPE2" => "albumArtist", "TCON" => "genre", "TDRC" => "date", "TCMP" => "compilation",
                    _ => id,
                }, Joined(Text(body))));
                break;
            case ['W', ..]:
                fields.Add(new TagField(id, Encoding.Latin1.GetString(body).TrimEnd('\0')));
                break;
            default:
                fields.Add(new TagField(id, Name(body)));
                break;
        }
    }

    private static string Joined(IReadOnlyList<string> values) => string.Join('\0', values);

    private static IReadOnlyList<string> Text(ReadOnlySpan<byte> body) => body.Length == 0 ? [""] : Decode(body[0], body[1..]);

    private static IReadOnlyList<string> Decode(byte encoding, ReadOnlySpan<byte> bytes)
    {
        var text = encoding switch
        {
            0 => Encoding.Latin1.GetString(bytes),
            1 => Utf16(bytes),
            2 => Encoding.BigEndianUnicode.GetString(bytes),
            3 => new UTF8Encoding(false, throwOnInvalidBytes: true).GetString(bytes),
            _ => throw new NotPlainException(),
        };
        return text.TrimEnd('\0').Split('\0').Select(v => v.TrimStart('\uFEFF')).ToList();
    }

    private static string Utf16(ReadOnlySpan<byte> bytes) => bytes.Length < 2 ? "" : bytes[0] == 0xFE && bytes[1] == 0xFF
        ? Encoding.BigEndianUnicode.GetString(bytes[2..]) : bytes[0] == 0xFF && bytes[1] == 0xFE ? Encoding.Unicode.GetString(bytes[2..]) : Encoding.Unicode.GetString(bytes);

    private static (string Text, byte[] Left) Terminated(byte encoding, ReadOnlySpan<byte> bytes)
    {
        var wide = encoding is 1 or 2;
        for (var i = 0; i + (wide ? 1 : 0) < bytes.Length; i += wide ? 2 : 1)
        {
            if (bytes[i] == 0 && (!wide || bytes[i + 1] == 0))
            {
                return (Joined(Decode(encoding, bytes[..i])), bytes[(i + (wide ? 2 : 1))..].ToArray());
            }
        }

        throw new NotPlainException();
    }

    // Vorbis comments, in FLAC and in Ogg

    private static void ReadComments(ReadOnlySpan<byte> block, List<TagField> fields)
    {
        var at = 0;
        _ = Next(block, ref at);
        var count = BinaryPrimitives.ReadUInt32LittleEndian(block[at..]);
        at += 4;
        for (var i = 0u; i < count; i++)
        {
            var comment = Encoding.UTF8.GetString(Next(block, ref at));
            var equals = comment.IndexOf('=', StringComparison.Ordinal);
            if (equals < 0)
            {
                throw new NotPlainException();
            }

            var (name, value) = (comment[..equals].ToUpperInvariant(), comment[(equals + 1)..]);
            switch (name)
            {
                case "METADATA_BLOCK_PICTURE":
                    fields.Add(FlacPicture(Convert.FromBase64String(value)));
                    break;
                case "TRACKNUMBER":
                    fields.AddRange(Pair("track", "trackTotal", value));
                    break;
                case "DISCNUMBER":
                    fields.AddRange(Pair("disc", "discTotal", value));
                    break;
                case "TRACKTOTAL" or "TOTALTRACKS":
                    fields.Add(new TagField("trackTotal", Number(value)));
                    break;
                case "DISCTOTAL" or "TOTALDISCS":
                    fields.Add(new TagField("discTotal", Number(value)));
                    break;
                default:
                    fields.Add(new TagField(name switch
                    {
                        "TITLE" => "title", "ARTIST" => "artist", "ALBUM" => "album", "ALBUMARTIST" => "albumArtist", "GENRE" => "genre", "DATE" => "date",
                        "COMMENT" => "comment", "COMPILATION" or "ITUNESCOMPILATION" => "compilation", "LYRICS" or "UNSYNCEDLYRICS" => "lyrics",
                        _ => "x:" + TagReader.NormalizeKey(name),
                    }, value) { Raw = name });
                    break;
            }
        }

        static ReadOnlySpan<byte> Next(ReadOnlySpan<byte> block, ref int at)
        {
            var length = checked((int)BinaryPrimitives.ReadUInt32LittleEndian(block[at..]));
            var value = block.Slice(at + 4, length);
            at += 4 + length;
            return value;
        }
    }

    private static TagField FlacPicture(ReadOnlySpan<byte> block)
    {
        static int Int(ReadOnlySpan<byte> bytes) => checked((int)BinaryPrimitives.ReadUInt32BigEndian(bytes));
        var type = Int(block);
        var mime = Int(block[4..]);
        var at = 8 + mime;
        var length = Int(block[at..]);
        var description = Encoding.UTF8.GetString(block.Slice(at + 4, length));
        at += 4 + length + 16;
        return Picture(type, description, block.Slice(at + 4, Int(block[at..])));
    }

    private static AudioContent ReadFlac(Stream stream)
    {
        if (!ReadAt(stream, 0, 4).AsSpan().SequenceEqual("fLaC"u8))
        {
            throw new NotPlainException();
        }

        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var fields = new List<TagField>();
        var at = 4L;
        for (var last = false; !last;)
        {
            var header = ReadAt(stream, at, 4);
            last = (header[0] & 0x80) != 0;
            var length = (header[1] << 16) | (header[2] << 8) | header[3];
            var block = ReadAt(stream, at + 4, length);
            at += 4 + length;
            switch (header[0] & 0x7F)
            {
                case 0:
                    hash.AppendData(block);
                    break;
                case 1:
                    break;
                case 4:
                    ReadComments(block, fields);
                    break;
                case 6:
                    fields.Add(FlacPicture(block));
                    break;
                case var type:
                    fields.Add(new TagField("block:" + type.ToString(CultureInfo.InvariantCulture), Name(block)));
                    break;
            }
        }

        if (at >= stream.Length)
        {
            throw new NotPlainException();
        }

        Hash(hash, stream, at, stream.Length);
        return new AudioContent(Name(hash), fields);
    }

    // Ogg: the packets of the headers one by one, then the pages of the sound without their numbers and checksums, which move with the size of the tags

    private sealed record OggPage(byte Flags, long Granule, uint Serial, uint Number, byte[] Lacing, byte[] Body);

    private static AudioContent ReadOgg(Stream stream)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var fields = new List<TagField>();
        var packet = new List<byte>();
        var packets = 0;
        var headers = 2;
        uint? serial = null;
        var number = 0u;
        var ended = false;
        for (var at = 0L; at < stream.Length;)
        {
            var page = ReadPage(stream, ref at);
            serial ??= page.Serial;
            if (page.Serial != serial || page.Number != number++ || ended)
            {
                throw new NotPlainException();
            }

            ended = (page.Flags & 0x04) != 0;
            if (packets == headers)
            {
                Append(hash, $"{page.Flags & 0x07}|{page.Granule}|{page.Lacing.Length}");
                hash.AppendData(page.Lacing);
                hash.AppendData(page.Body);
                continue;
            }

            var offset = 0;
            foreach (var part in page.Lacing)
            {
                if (packets == headers)
                {
                    // The sound has to begin on a page of its own.
                    throw new NotPlainException();
                }

                packet.AddRange(page.Body.AsSpan(offset, part));
                offset += part;
                if (part == 255)
                {
                    continue;
                }

                var whole = packet.ToArray();
                packet.Clear();
                if (packets == 0)
                {
                    headers = whole.AsSpan().StartsWith("OpusHead"u8) ? 2 : whole.AsSpan().StartsWith("\u0001vorbis"u8) ? 3 : throw new NotPlainException();
                }

                if (packets == 1)
                {
                    var magic = headers == 2 ? 8 : 7;
                    if (!whole.AsSpan(0, magic).SequenceEqual(headers == 2 ? "OpusTags"u8 : "\u0003vorbis"u8))
                    {
                        throw new NotPlainException();
                    }

                    ReadComments(whole.AsSpan(magic), fields);
                }
                else
                {
                    Append(hash, whole.Length.ToString(CultureInfo.InvariantCulture));
                    hash.AppendData(whole);
                }

                packets++;
            }
        }

        return packets == headers ? new AudioContent(Name(hash), fields) : throw new NotPlainException();
    }

    private static OggPage ReadPage(Stream stream, ref long at)
    {
        var header = ReadAt(stream, at, 27);
        if (!header.AsSpan(0, 4).SequenceEqual("OggS"u8))
        {
            throw new NotPlainException();
        }

        var lacing = ReadAt(stream, at + 27, header[26]);
        var body = ReadAt(stream, at + 27 + lacing.Length, lacing.Sum(b => b));
        at += 27 + lacing.Length + body.Length;
        var expected = BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(22));
        header.AsSpan(22, 4).Clear();
        if (Crc(body, Crc(lacing, Crc(header, 0))) != expected)
        {
            throw new NotPlainException();
        }

        return new OggPage(header[5], BinaryPrimitives.ReadInt64LittleEndian(header.AsSpan(6)), BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(14)),
            BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(18)), lacing, body);
    }

    private static readonly uint[] CrcTable = Enumerable.Range(0, 256).Select(i =>
    {
        var value = (uint)i << 24;
        for (var bit = 0; bit < 8; bit++)
        {
            value = (value & 0x80000000) != 0 ? (value << 1) ^ 0x04C11DB7 : value << 1;
        }

        return value;
    }).ToArray();

    private static uint Crc(ReadOnlySpan<byte> bytes, uint crc)
    {
        foreach (var value in bytes)
        {
            crc = (crc << 8) ^ CrcTable[(crc >> 24) ^ value];
        }

        return crc;
    }

    // MP4: the media data and the index of it; the chunks are named by their place in the media data, as the data moves with the size of the tags

    private static readonly HashSet<string> Boxes = ["moov", "trak", "mdia", "minf", "stbl", "edts", "dinf"];

    private static readonly HashSet<string> Space = ["free", "skip", "wide"];

    private static AudioContent ReadMp4(Stream stream)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var fields = new List<TagField>();
        var top = BoxesIn(stream, 0, stream.Length).ToList();
        if (top.Count(b => b.Type == "moov") != 1 || top.All(b => b.Type != "mdat") || top.Any(b => b.Type is "moof" or "mfra" or "sidx"))
        {
            throw new NotPlainException();
        }

        var media = top.Where(b => b.Type == "mdat").ToList();
        foreach (var box in top.Where(b => !Space.Contains(b.Type) && b.Type != "moov"))
        {
            Append(hash, $"{box.Type}|{box.End - box.Start}");
            Hash(hash, stream, box.Start, box.End);
        }

        Walk(top.Single(b => b.Type == "moov"));
        return new AudioContent(Name(hash), fields);

        void Walk((string Type, long Start, long End) parent)
        {
            Append(hash, "(" + parent.Type);
            foreach (var box in BoxesIn(stream, parent.Start, parent.End).Where(b => !Space.Contains(b.Type)))
            {
                if (Boxes.Contains(box.Type))
                {
                    Walk(box);
                }
                else if (box.Type == "udta" && parent.Type == "moov")
                {
                    ReadUserData(stream, box.Start, box.End, fields);
                }
                else if (box.Type is "stco" or "co64")
                {
                    var table = ReadAt(stream, box.Start, box.End - box.Start);
                    var size = box.Type == "stco" ? 4 : 8;
                    for (var i = 0; i < BinaryPrimitives.ReadUInt32BigEndian(table.AsSpan(4)); i++)
                    {
                        var entry = table.AsSpan(8 + i * size);
                        var offset = size == 4 ? BinaryPrimitives.ReadUInt32BigEndian(entry) : BinaryPrimitives.ReadInt64BigEndian(entry);
                        var at = media.FindIndex(m => offset >= m.Start && offset < m.End);
                        Append(hash, at < 0 ? throw new NotPlainException() : $"chunk|{at}|{offset - media[at].Start}");
                    }
                }
                else
                {
                    Append(hash, $"{box.Type}|{box.End - box.Start}");
                    Hash(hash, stream, box.Start, box.End);
                }
            }

            Append(hash, ")");
        }
    }

    private static IEnumerable<(string Type, long Start, long End)> BoxesIn(Stream stream, long from, long to)
    {
        for (var at = from; at < to;)
        {
            if (to - at < 8)
            {
                // Four zero bytes end the user data of some programs.
                if (ReadAt(stream, at, to - at).Any(b => b != 0))
                {
                    throw new NotPlainException();
                }

                yield break;
            }

            var header = ReadAt(stream, at, 8);
            long size = BinaryPrimitives.ReadUInt32BigEndian(header);
            var start = at + 8;
            if (size == 1)
            {
                size = BinaryPrimitives.ReadInt64BigEndian(ReadAt(stream, start, 8));
                start += 8;
            }
            else if (size == 0)
            {
                size = to - at;
            }

            if (size < start - at || at + size > to)
            {
                throw new NotPlainException();
            }

            yield return (Encoding.Latin1.GetString(header, 4, 4), start, at + size);
            at += size;
        }
    }

    private static void ReadUserData(Stream stream, long from, long to, List<TagField> fields)
    {
        foreach (var box in BoxesIn(stream, from, to).Where(b => !Space.Contains(b.Type)))
        {
            if (box.Type != "meta")
            {
                fields.Add(new TagField("udta:" + box.Type, Name(ReadAt(stream, box.Start, box.End - box.Start))));
                continue;
            }

            foreach (var part in BoxesIn(stream, box.Start + 4, box.End).Where(b => !Space.Contains(b.Type)))
            {
                if (part.Type != "ilst")
                {
                    fields.Add(new TagField("meta:" + part.Type, Name(ReadAt(stream, part.Start, part.End - part.Start))));
                    continue;
                }

                foreach (var item in BoxesIn(stream, part.Start, part.End).Where(b => !Space.Contains(b.Type)))
                {
                    ReadItem(stream, item, fields);
                }
            }
        }
    }

    private static void ReadItem(Stream stream, (string Type, long Start, long End) item, List<TagField> fields)
    {
        var name = default(string);
        var mean = default(string);
        var values = new List<(uint Kind, byte[] Bytes)>();
        foreach (var box in BoxesIn(stream, item.Start, item.End))
        {
            var bytes = ReadAt(stream, box.Start, box.End - box.Start);
            switch (box.Type)
            {
                case "data":
                    values.Add((BinaryPrimitives.ReadUInt32BigEndian(bytes), bytes[8..]));
                    break;
                case "name":
                    name = Encoding.UTF8.GetString(bytes.AsSpan(4));
                    break;
                case "mean":
                    mean = Encoding.UTF8.GetString(bytes.AsSpan(4));
                    break;
                default:
                    throw new NotPlainException();
            }
        }

        if (item.Type is "trkn" or "disk")
        {
            foreach (var (_, bytes) in values)
            {
                var (number, total) = item.Type == "trkn" ? ("track", "trackTotal") : ("disc", "discTotal");
                fields.AddRange(Pair(number, total, $"{BinaryPrimitives.ReadUInt16BigEndian(bytes.AsSpan(2))}/{BinaryPrimitives.ReadUInt16BigEndian(bytes.AsSpan(4))}"));
            }

            return;
        }

        if (item.Type == "covr")
        {
            fields.AddRange(values.Select(v => Picture(0, null, v.Bytes)));
            return;
        }

        var key = item.Type switch
        {
            "\u00A9nam" => "title", "\u00A9ART" => "artist", "\u00A9alb" => "album", "aART" => "albumArtist", "\u00A9day" => "date", "\u00A9gen" => "genre",
            "\u00A9cmt" => "comment", "cpil" => "compilation", "\u00A9lyr" => "lyrics", "----" => "x:" + TagReader.NormalizeKey(name ?? ""), _ => item.Type,
        };
        fields.Add(new TagField(key, string.Join('\0', values.Select(v => v.Kind == 1 ? Encoding.UTF8.GetString(v.Bytes) : $"{v.Kind}:{Convert.ToHexStringLower(v.Bytes)}")))
        {
            Raw = item.Type == "----" ? mean + ":" + name : item.Type,
        });
    }
}

/// <summary>
/// One field of the tags of a file.
/// </summary>
/// <param name="Key">
/// What it says: the same name in every container for what an edit can change, the name of the container for everything else.
/// </param>
/// <param name="Value">
/// Its text, or the hash of its bytes.
/// </param>
internal sealed record TagField(string Key, string Value)
{
    /// <summary>
    /// The key of the pictures.
    /// </summary>
    public const string Picture = "picture";

    /// <summary>
    /// The name as the program that wrote it spelled it.
    /// </summary>
    public string? Raw { get; init; }
}
