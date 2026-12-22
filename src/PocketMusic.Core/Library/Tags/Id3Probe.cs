using System.Text;

namespace PocketMusic.Core.Library.Tags;

/// <summary>
/// What the ID3 tags of an MP3 say about themselves: the text encoding of each frame, the MusicBrainz UFID and whether the
/// tag block parses. The tag reader does not expose per-frame encodings, and the cp1251 rule needs them.
/// </summary>
public sealed class Id3Info
{
    /// <summary>
    /// Whether the file starts with an ID3v2 tag.
    /// </summary>
    public bool HasV2 { get; init; }

    /// <summary>
    /// Whether the file ends with an ID3v1 tag.
    /// </summary>
    public bool HasV1 { get; init; }

    /// <summary>
    /// Whether the ID3v2 tag block is damaged (a frame runs past the end of the tag, a frame ID is invalid).
    /// </summary>
    public bool IsCorrupt { get; init; }

    /// <summary>
    /// Encoding byte of the first instance of each text frame, keyed by the four-character frame ID
    /// (ID3v2.2 IDs are mapped to their v2.3 equivalents).
    /// </summary>
    public IReadOnlyDictionary<string, byte> TextEncodings { get; init; } = new Dictionary<string, byte>();

    /// <summary>
    /// Recording MBID from the <c>UFID</c> frame owned by <c>http://musicbrainz.org</c>.
    /// </summary>
    public string? MusicBrainzRecordingId { get; init; }

    /// <summary>
    /// Whether the ID3v2 date frames give a month and day (<c>TDRC</c> as <c>yyyy-MM-dd</c>, or a <c>TDAT</c> frame);
    /// <see langword="null"/> when the tag has no date frame.
    /// </summary>
    public bool? DateHasDay { get; init; }

    /// <summary>
    /// Gets the text of the first unsynchronized lyrics frame (USLT) as it is written, or <see langword="null"/> without one. The
    /// lyrics reader falls back on it when the tag library takes the text for an LRC and reads no line out of it.
    /// </summary>
    public string? UnsynchronizedLyrics { get; init; }

    /// <summary>
    /// Whether the field stored in <paramref name="frameId"/> was written in a single-byte encoding (ISO-8859-1 or ID3v1).
    /// </summary>
    /// <param name="frameId">
    /// ID3v2.3 frame ID (<c>TIT2</c>, <c>TPE1</c>...).
    /// </param>
    /// <param name="inV1">
    /// Whether ID3v1 has this field, so that the value may come from it.
    /// </param>
    /// <returns>
    /// <see langword="true"/> for a single-byte field.
    /// </returns>
    public bool IsSingleByte(string frameId, bool inV1)
    {
        if (TextEncodings.TryGetValue(frameId, out var encoding))
        {
            return encoding == 0;
        }

        return HasV1 && inV1;
    }
}

/// <summary>
/// Reads the structure of the ID3 tags of an MP3 without decoding their text.
/// </summary>
public static class Id3Probe
{
    private static readonly Dictionary<string, string> V22 = new()
    {
        ["TT2"] = "TIT2", ["TP1"] = "TPE1", ["TP2"] = "TPE2", ["TAL"] = "TALB", ["TCO"] = "TCON",
        ["TRK"] = "TRCK", ["TPA"] = "TPOS", ["TYE"] = "TYER", ["TXX"] = "TXXX", ["UFI"] = "UFID",
        ["TDA"] = "TDAT", ["ULT"] = "USLT",
    };

    /// <summary>
    /// Probes the tags of a seekable stream.
    /// </summary>
    /// <param name="stream">
    /// Readable, seekable stream of an MP3 file.
    /// </param>
    /// <returns>
    /// What was found; never throws for damaged input.
    /// </returns>
    public static Id3Info Probe(Stream stream)
    {
        var hasV1 = false;
        if (stream.Length >= 128)
        {
            stream.Position = stream.Length - 128;
            var tag = new byte[3];
            hasV1 = stream.Read(tag) == 3 && tag.AsSpan().SequenceEqual("TAG"u8);
        }

        stream.Position = 0;
        var header = new byte[10];
        if (stream.Read(header) < 10 || !header.AsSpan().StartsWith("ID3"u8))
        {
            return new Id3Info { HasV1 = hasV1 };
        }

        var major = header[3];
        var flags = header[5];
        var size = Syncsafe(header.AsSpan(6));
        if (major is < 2 or > 4 || size < 0)
        {
            return new Id3Info { HasV1 = hasV1, HasV2 = true, IsCorrupt = true };
        }

        var body = new byte[(int)Math.Min(size, Math.Max(0, stream.Length - 10))];
        var read = 0;
        while (read < body.Length)
        {
            var n = stream.Read(body, read, body.Length - read);
            if (n == 0)
            {
                break;
            }

            read += n;
        }

        if (read < size)
        {
            return new Id3Info { HasV1 = hasV1, HasV2 = true, IsCorrupt = true };
        }

        if ((flags & 0x80) != 0 && major < 4)
        {
            body = RemoveUnsynchronisation(body);
        }

        var position = 0;
        if ((flags & 0x40) != 0 && major >= 3)
        {
            if (body.Length < 4)
            {
                return new Id3Info { HasV1 = hasV1, HasV2 = true, IsCorrupt = true };
            }

            var extended = major == 4 ? Syncsafe(body) : BigEndian(body);
            var start = major == 4 ? (long)extended : extended + 4L;
            if (extended < 0 || start < 4 || start > body.Length)
            {
                return new Id3Info { HasV1 = hasV1, HasV2 = true, IsCorrupt = true };
            }

            position = (int)start;
        }

        var encodings = new Dictionary<string, byte>();
        string? recordingId = null;
        string? lyrics = null;
        bool? dateHasDay = null;
        var corrupt = false;
        var idLength = major == 2 ? 3 : 4;
        var headerLength = major == 2 ? 6 : 10;
        while (position + headerLength <= body.Length)
        {
            if (body[position] == 0)
            {
                break;
            }

            var id = Encoding.ASCII.GetString(body, position, idLength);
            if (!id.All(c => c is >= 'A' and <= 'Z' or >= '0' and <= '9'))
            {
                corrupt = true;
                break;
            }

            int frameSize;
            var formatFlags = 0;
            if (major == 2)
            {
                frameSize = body[position + 3] << 16 | body[position + 4] << 8 | body[position + 5];
                id = V22.GetValueOrDefault(id, id);
            }
            else
            {
                frameSize = major == 4 ? Version4Size(body, position) : BigEndian(body.AsSpan(position + 4));
                formatFlags = body[position + 9];
            }

            var dataStart = position + headerLength;
            if (frameSize < 0 || (long)dataStart + frameSize > body.Length)
            {
                corrupt = true;
                break;
            }

            var data = body.AsSpan(dataStart, frameSize);
            if (major == 4 && (formatFlags & 0x01) != 0 && data.Length >= 4)
            {
                data = data[4..];
            }

            var opaque = major == 3 ? (formatFlags & 0xC0) != 0 : major == 4 && (formatFlags & 0x0C) != 0;
            if (!opaque && data.Length > 0)
            {
                if (id[0] == 'T' && !encodings.ContainsKey(id))
                {
                    encodings[id] = data[0];
                }

                if (id is "TDRC" or "TYER" or "TDAT")
                {
                    var digits = DateText(data);
                    var hasDay = id == "TDAT" ? digits.Length == 4 : id == "TDRC" && digits.Length >= 8;
                    dateHasDay = dateHasDay == true || hasDay;
                }

                if (id == "USLT" && lyrics is null)
                {
                    lyrics = LyricsText(data);
                }

                if (id == "UFID")
                {
                    var zero = data.IndexOf((byte)0);
                    if (zero > 0 && Encoding.Latin1.GetString(data[..zero]) == "http://musicbrainz.org")
                    {
                        recordingId = Encoding.ASCII.GetString(data[(zero + 1)..]).Trim('\0', ' ');
                    }
                }
            }

            position = dataStart + frameSize;
        }

        return new Id3Info
        {
            HasV1 = hasV1,
            HasV2 = true,
            IsCorrupt = corrupt,
            TextEncodings = encodings,
            MusicBrainzRecordingId = string.IsNullOrEmpty(recordingId) ? null : recordingId,
            DateHasDay = dateHasDay,
            UnsynchronizedLyrics = string.IsNullOrWhiteSpace(lyrics) ? null : lyrics,
        };
    }

    /// <summary>
    /// The text of an unsynchronized lyrics frame: the encoding, three bytes of the language, the description up to its terminator,
    /// then the lyrics.
    /// </summary>
    private static string? LyricsText(ReadOnlySpan<byte> frame)
    {
        if (frame.Length < 5)
        {
            return null;
        }

        var encoding = frame[0];
        var rest = frame[4..];
        var wide = encoding is 1 or 2;
        var text = rest;
        for (var i = 0; i + (wide ? 1 : 0) < rest.Length; i += wide ? 2 : 1)
        {
            if (rest[i] == 0 && (!wide || rest[i + 1] == 0))
            {
                text = rest[(i + (wide ? 2 : 1))..];
                break;
            }
        }

        try
        {
            var decoded = encoding switch
            {
                1 when text.Length >= 2 && text[0] == 0xFE && text[1] == 0xFF => Encoding.BigEndianUnicode.GetString(text[2..]),
                1 when text.Length >= 2 && text[0] == 0xFF && text[1] == 0xFE => Encoding.Unicode.GetString(text[2..]),
                1 => Encoding.Unicode.GetString(text),
                2 => Encoding.BigEndianUnicode.GetString(text),
                3 => Encoding.UTF8.GetString(text),
                _ => Encoding.Latin1.GetString(text),
            };
            decoded = decoded.TrimEnd('\0');

            // Old taggers wrote cp1251 into the single-byte encoding.
            return encoding == 0 && LegacyCyrillicDecoder.LooksLikeMojibake(decoded) ? LegacyCyrillicDecoder.TryDecode(decoded) ?? decoded : decoded;
        }
        catch (ArgumentException)
        {
            return null;
        }
    }

    /// <summary>
    /// The digits of the date part of the first value of a date text frame (<c>2001-01-01T10:00</c> gives <c>20010101</c>).
    /// </summary>
    private static string DateText(ReadOnlySpan<byte> frame)
    {
        var encoding = frame[0] switch
        {
            1 when frame.Length >= 3 && frame[1] == 0xFE && frame[2] == 0xFF => Encoding.BigEndianUnicode,
            1 => Encoding.Unicode,
            2 => Encoding.BigEndianUnicode,
            3 => Encoding.UTF8,
            _ => Encoding.Latin1,
        };
        var text = encoding.GetString(frame[1..]).TrimStart('\uFEFF');
        var end = text.IndexOfAny(['\0', 'T', ' ', '/']);
        return new string((end >= 0 ? text[..end] : text).Where(char.IsAsciiDigit).ToArray());
    }

    /// <summary>
    /// The size of a version 2.4 frame. The standard packs it into 7 bits per byte; old iTunes wrote a plain number. The plain one is taken
    /// only when it leads to the next frame and the standard one does not.
    /// </summary>
    private static int Version4Size(ReadOnlySpan<byte> body, int position)
    {
        var standard = Syncsafe(body[(position + 4)..]);
        var plain = BigEndian(body[(position + 4)..]);
        return standard != plain && Landing(body, position, plain) > Landing(body, position, standard) ? plain : standard;
    }

    /// <summary>
    /// How well a frame size fits: 2 when the next frame or the end of the tag follows, 1 for what may be padding, 0 for anything else.
    /// </summary>
    private static int Landing(ReadOnlySpan<byte> body, int position, int size)
    {
        var next = position + 10L + size;
        if (size < 0 || next > body.Length)
        {
            return 0;
        }

        var rest = body[(int)next..];
        if (rest.IsEmpty)
        {
            return 2;
        }

        if (rest[0] == 0)
        {
            return 1;
        }

        // Capital letters of a text look like the name of a frame: the size behind the name has to fit as well.
        return rest.Length >= 10 && !rest[..4].ContainsAnyExcept("ABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789"u8)
            && (Fits(Syncsafe(rest[4..]), rest) || Fits(BigEndian(rest[4..]), rest)) ? 2 : 0;

        static bool Fits(int size, ReadOnlySpan<byte> rest) => size >= 0 && size <= rest.Length - 10;
    }

    private static int Syncsafe(ReadOnlySpan<byte> bytes)
    {
        if ((bytes[0] | bytes[1] | bytes[2] | bytes[3]) >= 0x80)
        {
            return -1;
        }

        return bytes[0] << 21 | bytes[1] << 14 | bytes[2] << 7 | bytes[3];
    }

    private static int BigEndian(ReadOnlySpan<byte> bytes)
    {
        var value = (uint)(bytes[0] << 24 | bytes[1] << 16 | bytes[2] << 8 | bytes[3]);
        return value > int.MaxValue ? -1 : (int)value;
    }

    private static byte[] RemoveUnsynchronisation(byte[] data)
    {
        var result = new List<byte>(data.Length);
        for (var i = 0; i < data.Length; i++)
        {
            result.Add(data[i]);
            if (data[i] == 0xFF && i + 1 < data.Length && data[i + 1] == 0x00)
            {
                i++;
            }
        }

        return result.ToArray();
    }
}
