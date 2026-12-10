using System.Buffers.Binary;
using System.Globalization;
using System.Text;

namespace PocketMusic.Core.Library.Tags;

/// <summary>
/// Containers the library accepts.
/// </summary>
public enum ContainerKind
{
    /// <summary>
    /// MPEG-1/2 Layer III, with or without ID3 tags.
    /// </summary>
    Mp3,

    /// <summary>
    /// MP4 (M4A) with AAC.
    /// </summary>
    Mp4,

    /// <summary>
    /// Native FLAC.
    /// </summary>
    Flac,

    /// <summary>
    /// Ogg with Opus or Vorbis.
    /// </summary>
    Ogg,

    /// <summary>
    /// WebM with Opus.
    /// </summary>
    WebM,
}

/// <summary>
/// Outcome of looking at a file's first bytes.
/// </summary>
public enum SniffStatus
{
    /// <summary>
    /// A supported container and codec.
    /// </summary>
    Supported,

    /// <summary>
    /// A recognised audio format the library does not accept (WAV, WMA, ALAC, Ogg FLAC…).
    /// </summary>
    Unsupported,

    /// <summary>
    /// A recognised non-audio file (an image or a document); skipped without a log entry.
    /// </summary>
    NotAudio,

    /// <summary>
    /// Nothing recognisable: damaged, cut short or unknown.
    /// </summary>
    Unreadable,
}

/// <summary>
/// What <see cref="ContainerSniffer"/> found.
/// </summary>
/// <param name="Status">
/// Whether the file is accepted.
/// </param>
/// <param name="Container">
/// The container when supported.
/// </param>
/// <param name="Codec">
/// Codec name stored in the library (<c>mp3</c>, <c>aac</c>, <c>flac</c>, <c>opus</c>, <c>vorbis</c>) or the rejected format.
/// </param>
/// <param name="Reason">
/// Why the file is rejected.
/// </param>
/// <param name="SampleRate">
/// Sample rate read from the container header, when the tag reader cannot provide it (WebM).
/// </param>
/// <param name="Channels">
/// Channel count read from the container header (WebM).
/// </param>
public sealed record SniffResult(
    SniffStatus Status,
    ContainerKind? Container,
    string Codec,
    string? Reason = null,
    int? SampleRate = null,
    int? Channels = null)
{
    /// <summary>
    /// Value of <c>file.container</c>.
    /// </summary>
    public string ContainerName => Container switch
    {
        ContainerKind.Mp3 => "mp3",
        ContainerKind.Mp4 => "mp4",
        ContainerKind.Flac => "flac",
        ContainerKind.Ogg => "ogg",
        ContainerKind.WebM => "webm",
        _ => "",
    };

    /// <summary>
    /// MIME type handed to the tag reader.
    /// </summary>
    public string MimeType => Container switch
    {
        ContainerKind.Mp3 => "audio/mpeg",
        ContainerKind.Mp4 => "audio/mp4",
        ContainerKind.Flac => "audio/flac",
        ContainerKind.Ogg => "audio/ogg",
        ContainerKind.WebM => "audio/webm",
        _ => "application/octet-stream",
    };

    internal static SniffResult Ok(ContainerKind container, string codec, int? sampleRate = null, int? channels = null)
    {
        return new SniffResult(SniffStatus.Supported, container, codec, null, sampleRate, channels);
    }

    internal static SniffResult Rejected(string format)
    {
        return new SniffResult(SniffStatus.Unsupported, null, format, "формат не поддерживается: " + format);
    }

    internal static SniffResult NotAudioFile(string format)
    {
        return new SniffResult(SniffStatus.NotAudio, null, format);
    }

    internal static SniffResult Damaged(string detail)
    {
        return new SniffResult(SniffStatus.Unreadable, null, "", "файл не читается: " + detail);
    }
}

/// <summary>
/// Recognises the container and codec of a file by its content; the extension does not matter.
/// </summary>
public static class ContainerSniffer
{
    private const int SyncSearchWindow = 64 * 1024;

    private static readonly int[] Mpeg1Layer3Bitrates = [0, 32, 40, 48, 56, 64, 80, 96, 112, 128, 160, 192, 224, 256, 320];
    private static readonly int[] Mpeg2Layer3Bitrates = [0, 8, 16, 24, 32, 40, 48, 56, 64, 80, 96, 112, 128, 144, 160];
    private static readonly int[][] SampleRates = [[11025, 12000, 8000], [], [22050, 24000, 16000], [44100, 48000, 32000]];

    /// <summary>
    /// Sniffs the file at <paramref name="path"/>.
    /// </summary>
    /// <param name="path">
    /// Absolute path of the file.
    /// </param>
    /// <returns>
    /// The result; I/O errors give <see cref="SniffStatus.Unreadable"/>.
    /// </returns>
    public static SniffResult Sniff(string path, Func<string, Stream>? open = null)
    {
        try
        {
            using var stream = open?.Invoke(path) ?? new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 4096);
            return Sniff(stream);
        }
        catch (IOException exception)
        {
            return SniffResult.Damaged(exception.Message);
        }
        catch (UnauthorizedAccessException exception)
        {
            return SniffResult.Damaged(exception.Message);
        }
    }

    /// <summary>
    /// Sniffs a seekable stream from its start.
    /// </summary>
    /// <param name="stream">
    /// Readable, seekable stream.
    /// </param>
    /// <returns>
    /// The result.
    /// </returns>
    public static SniffResult Sniff(Stream stream)
    {
        stream.Position = 0;
        var head = new byte[16];
        var read = ReadAtMost(stream, head);
        if (read < 4)
        {
            return SniffResult.Damaged("слишком короткий");
        }

        var span = head.AsSpan(0, read);
        if (span.StartsWith("ID3"u8))
        {
            return SniffAfterId3(stream, span);
        }

        if (span.StartsWith("fLaC"u8))
        {
            return SniffResult.Ok(ContainerKind.Flac, "flac");
        }

        if (span.StartsWith("OggS"u8))
        {
            return SniffOgg(stream);
        }

        if (read >= 8 && span.Slice(4, 4).SequenceEqual("ftyp"u8))
        {
            return SniffMp4(stream);
        }

        if (span.StartsWith(new byte[] { 0x1A, 0x45, 0xDF, 0xA3 }))
        {
            return SniffEbml(stream);
        }

        if (read >= 12 && span.StartsWith("RIFF"u8))
        {
            var form = Encoding.ASCII.GetString(span.Slice(8, 4));
            return form switch
            {
                "WAVE" => SniffResult.Rejected("WAV"),
                "WEBP" => SniffResult.NotAudioFile("WebP"),
                _ => SniffResult.Rejected("RIFF " + form),
            };
        }

        if (span.StartsWith(new byte[] { 0x30, 0x26, 0xB2, 0x75, 0x8E, 0x66, 0xCF, 0x11 }))
        {
            return SniffResult.Rejected("WMA");
        }

        if (span.StartsWith("FORM"u8) || span.StartsWith("MAC "u8) || span.StartsWith("wvpk"u8) || span.StartsWith("MPCK"u8))
        {
            return SniffResult.Rejected(Encoding.ASCII.GetString(span[..4]).Trim());
        }

        if (span.StartsWith(new byte[] { 0xFF, 0xD8, 0xFF }) || span.StartsWith(new byte[] { 0x89, 0x50, 0x4E, 0x47 })
            || span.StartsWith("GIF8"u8) || span.StartsWith("%PDF"u8))
        {
            return SniffResult.NotAudioFile("image");
        }

        return SniffMpegFrames(stream, 0) ?? SniffResult.Damaged("неизвестный формат");
    }

    private static SniffResult SniffAfterId3(Stream stream, ReadOnlySpan<byte> head)
    {
        if (head.Length < 10)
        {
            return SniffResult.Damaged("обрезан заголовок ID3");
        }

        var size = (head[6] & 0x7F) << 21 | (head[7] & 0x7F) << 14 | (head[8] & 0x7F) << 7 | (head[9] & 0x7F);
        var footer = (head[5] & 0x10) != 0 ? 10 : 0;
        long offset = 10 + size + footer;
        if (offset >= stream.Length)
        {
            return SniffResult.Damaged("файл обрезан внутри тегов");
        }

        stream.Position = offset;
        var marker = new byte[4];
        if (ReadAtMost(stream, marker) == 4 && marker.AsSpan().SequenceEqual("fLaC"u8))
        {
            return SniffResult.Ok(ContainerKind.Flac, "flac");
        }

        return SniffMpegFrames(stream, offset) ?? SniffResult.Damaged("после тегов нет звука");
    }

    private static SniffResult? SniffMpegFrames(Stream stream, long start)
    {
        stream.Position = start;
        var window = new byte[(int)Math.Min(SyncSearchWindow, stream.Length - start)];
        var length = ReadAtMost(stream, window);
        for (var i = 0; i + 4 <= length; i++)
        {
            if (window[i] != 0xFF || (window[i + 1] & 0xE0) != 0xE0)
            {
                continue;
            }

            var layer = (window[i + 1] >> 1) & 3;
            var frame = Layer3FrameLength(window.AsSpan(i));
            if (frame is null)
            {
                if (layer is 2 or 3 && i == 0 && IsPlausibleMpegHeader(window.AsSpan(i)))
                {
                    return SniffResult.Rejected("MPEG audio layer " + (layer == 3 ? "I" : "II"));
                }

                continue;
            }

            // The frame must be complete, and followed by another frame, an ID3v1 tag or the end of the file.
            var next = i + frame.Value;
            var frameEnd = start + next;
            if (frameEnd > stream.Length)
            {
                continue;
            }

            if (frameEnd == stream.Length || FollowedByFrame(stream, window, length, next, frameEnd))
            {
                return SniffResult.Ok(ContainerKind.Mp3, "mp3");
            }
        }

        return null;
    }

    private static bool FollowedByFrame(Stream stream, byte[] window, int length, int next, long frameEnd)
    {
        ReadOnlySpan<byte> header;
        if (next + 4 <= length)
        {
            header = window.AsSpan(next, 4);
        }
        else
        {
            var buffer = new byte[4];
            stream.Position = frameEnd;
            if (ReadAtMost(stream, buffer) < 4)
            {
                return false;
            }

            header = buffer;
        }

        return Layer3FrameLength(header) is not null || header.StartsWith("TAG"u8);
    }

    private static bool IsPlausibleMpegHeader(ReadOnlySpan<byte> header)
    {
        var version = (header[1] >> 3) & 3;
        var bitrateIndex = header[2] >> 4;
        var sampleRateIndex = (header[2] >> 2) & 3;
        return version != 1 && bitrateIndex is not 0 and not 15 && sampleRateIndex != 3;
    }

    private static int? Layer3FrameLength(ReadOnlySpan<byte> header)
    {
        if (header.Length < 4 || header[0] != 0xFF || (header[1] & 0xE0) != 0xE0)
        {
            return null;
        }

        var version = (header[1] >> 3) & 3;
        var layer = (header[1] >> 1) & 3;
        var bitrateIndex = header[2] >> 4;
        var sampleRateIndex = (header[2] >> 2) & 3;
        var padding = (header[2] >> 1) & 1;
        if (version == 1 || layer != 1 || bitrateIndex is 0 or 15 || sampleRateIndex == 3)
        {
            return null;
        }

        var bitrate = (version == 3 ? Mpeg1Layer3Bitrates : Mpeg2Layer3Bitrates)[bitrateIndex] * 1000;
        var sampleRate = SampleRates[version][sampleRateIndex];
        var coefficient = version == 3 ? 144 : 72;
        return coefficient * bitrate / sampleRate + padding;
    }

    private static SniffResult SniffOgg(Stream stream)
    {
        stream.Position = 0;
        var header = new byte[27];
        if (ReadAtMost(stream, header) < 27)
        {
            return SniffResult.Damaged("обрезана страница Ogg");
        }

        var segments = new byte[header[26]];
        if (ReadAtMost(stream, segments) < segments.Length)
        {
            return SniffResult.Damaged("обрезана страница Ogg");
        }

        var packet = new byte[8];
        var read = ReadAtMost(stream, packet);
        var span = packet.AsSpan(0, read);
        if (span.StartsWith("OpusHead"u8))
        {
            return SniffResult.Ok(ContainerKind.Ogg, "opus");
        }

        if (span.StartsWith("\u0001vorbis"u8))
        {
            return SniffResult.Ok(ContainerKind.Ogg, "vorbis");
        }

        if (span.StartsWith("\u007fFLAC"u8))
        {
            return SniffResult.Rejected("Ogg FLAC");
        }

        if (span.StartsWith("Speex"u8))
        {
            return SniffResult.Rejected("Ogg Speex");
        }

        return SniffResult.Rejected("Ogg");
    }

    private static readonly HashSet<string> Mp4AudioFormats = ["mp4a", "alac", "ac-3", "ec-3", "Opus", "fLaC", ".mp3", "samr"];

    private static SniffResult SniffMp4(Stream stream)
    {
        var formats = new List<string>();
        CollectMp4SampleFormats(stream, 0, stream.Length, 0, formats);
        var codec = formats.FirstOrDefault(Mp4AudioFormats.Contains);
        return codec switch
        {
            null => SniffResult.Damaged("в MP4 нет звуковой дорожки"),
            "mp4a" => IsAac(formats) ? SniffResult.Ok(ContainerKind.Mp4, "aac") : SniffResult.Rejected("MP4 mp4a не AAC"),
            "alac" => SniffResult.Rejected("ALAC"),
            _ => SniffResult.Rejected("MP4 " + codec),
        };
    }

    // MPEG-4 audio object types of the AAC family: Main, LC, LTP, HE (SBR), HE v2 (PS), LD, ELD, xHE (USAC).
    private static readonly HashSet<int> AacObjectTypes = [1, 2, 4, 5, 23, 29, 39, 42];

    private static bool IsAac(List<string> formats)
    {
        // CollectMp4SampleFormats adds "esds:<object type indication>:<audio object type>" after an mp4a entry.
        var esds = formats.FirstOrDefault(f => f.StartsWith("esds:", StringComparison.Ordinal));
        if (esds is null)
        {
            return false;
        }

        var parts = esds.Split(':');
        var oti = int.Parse(parts[1], CultureInfo.InvariantCulture);
        var aot = int.Parse(parts[2], CultureInfo.InvariantCulture);
        return oti switch
        {
            0x40 => AacObjectTypes.Contains(aot),
            0x66 or 0x67 or 0x68 => true,
            _ => false,
        };
    }

    private static string? ReadEsds(ReadOnlySpan<byte> entry)
    {
        var at = entry.IndexOf("esds"u8);
        if (at < 4)
        {
            return null;
        }

        var p = at + 4 + 4;
        int? oti = null;
        var aot = 0;
        while (p + 2 <= entry.Length)
        {
            var tag = entry[p++];
            var size = 0;
            for (var i = 0; i < 4 && p < entry.Length; i++)
            {
                var b = entry[p++];
                size = size << 7 | (b & 0x7F);
                if ((b & 0x80) == 0)
                {
                    break;
                }
            }

            switch (tag)
            {
                case 0x03:
                    if (p + 3 > entry.Length)
                    {
                        return null;
                    }

                    var flags = entry[p + 2];
                    p += 3;
                    if ((flags & 0x80) != 0)
                    {
                        p += 2;
                    }

                    if ((flags & 0x40) != 0 && p < entry.Length)
                    {
                        p += 1 + entry[p];
                    }

                    if ((flags & 0x20) != 0)
                    {
                        p += 2;
                    }

                    continue;
                case 0x04:
                    if (p + 13 > entry.Length)
                    {
                        return null;
                    }

                    oti = entry[p];
                    p += 13;
                    continue;
                case 0x05:
                    if (p + 1 > entry.Length || oti is null)
                    {
                        return null;
                    }

                    aot = entry[p] >> 3;
                    if (aot == 31 && p + 2 <= entry.Length)
                    {
                        aot = 32 + ((entry[p] & 0x07) << 3 | entry[p + 1] >> 5);
                    }

                    return $"esds:{oti.Value.ToString(CultureInfo.InvariantCulture)}:{aot.ToString(CultureInfo.InvariantCulture)}";
                default:
                    p += size;
                    continue;
            }
        }

        return oti is null ? null : $"esds:{oti.Value.ToString(CultureInfo.InvariantCulture)}:{aot.ToString(CultureInfo.InvariantCulture)}";
    }

    private static void CollectMp4SampleFormats(Stream stream, long start, long end, int depth, List<string> formats)
    {
        if (depth > 8)
        {
            return;
        }

        var header = new byte[16];
        var position = start;
        while (position + 8 <= end)
        {
            stream.Position = position;
            if (ReadAtMost(stream, header.AsSpan(0, 8)) < 8)
            {
                return;
            }

            long size = BinaryPrimitives.ReadUInt32BigEndian(header);
            var type = Encoding.ASCII.GetString(header, 4, 4);
            var headerSize = 8;
            if (size == 1)
            {
                if (ReadAtMost(stream, header.AsSpan(8, 8)) < 8)
                {
                    return;
                }

                size = (long)BinaryPrimitives.ReadUInt64BigEndian(header.AsSpan(8));
                headerSize = 16;
            }
            else if (size == 0)
            {
                size = end - position;
            }

            if (size < headerSize || position + size > end)
            {
                return;
            }

            if (type is "moov" or "trak" or "mdia" or "minf" or "stbl")
            {
                CollectMp4SampleFormats(stream, position + headerSize, position + size, depth + 1, formats);
            }
            else if (type == "stsd")
            {
                // version/flags (4), entry count (4), then the first sample entry: size (4) + format (4).
                stream.Position = position + headerSize + 8;
                var entry = new byte[8];
                if (ReadAtMost(stream, entry) == 8)
                {
                    var format = Encoding.ASCII.GetString(entry, 4, 4);
                    formats.Add(format);
                    var entrySize = (int)Math.Min(BinaryPrimitives.ReadUInt32BigEndian(entry), 4096);
                    if (format == "mp4a" && entrySize > 8)
                    {
                        var body = new byte[entrySize - 8];
                        var read = ReadAtMost(stream, body);
                        if (ReadEsds(body.AsSpan(0, read)) is { } esds)
                        {
                            formats.Add(esds);
                        }
                    }
                }
            }

            position += size;
        }
    }

    private static SniffResult SniffEbml(Stream stream)
    {
        stream.Position = 0;
        var reader = new EbmlReader(stream);
        if (reader.ReadElement() is not { Id: 0x1A45DFA3 } ebml)
        {
            return SniffResult.Damaged("обрезан заголовок EBML");
        }

        string? docType = null;
        foreach (var child in reader.Children(ebml))
        {
            if (child.Id == 0x4282)
            {
                docType = reader.ReadString(child);
            }
        }

        stream.Position = ebml.DataEnd;
        if (reader.ReadElement() is not { Id: 0x18538067 } segment)
        {
            return SniffResult.Damaged("нет сегмента Matroska");
        }

        foreach (var child in reader.Children(segment))
        {
            if (child.Id == 0x1F43B675)
            {
                break;
            }

            if (child.Id != 0x1654AE6B)
            {
                continue;
            }

            foreach (var entry in reader.Children(child))
            {
                if (entry.Id != 0xAE)
                {
                    continue;
                }

                string? codecId = null;
                long? trackType = null;
                int? sampleRate = null;
                int? channels = null;
                foreach (var field in reader.Children(entry))
                {
                    switch (field.Id)
                    {
                        case 0x86:
                            codecId = reader.ReadString(field);
                            break;
                        case 0x83:
                            trackType = reader.ReadUnsigned(field);
                            break;
                        case 0xE1:
                            foreach (var audio in reader.Children(field))
                            {
                                if (audio.Id == 0xB5)
                                {
                                    sampleRate = (int)reader.ReadFloat(audio);
                                }
                                else if (audio.Id == 0x9F)
                                {
                                    channels = (int)reader.ReadUnsigned(audio);
                                }
                            }

                            break;
                    }
                }

                if (trackType != 2)
                {
                    continue;
                }

                if (docType == "webm" && codecId == "A_OPUS")
                {
                    return SniffResult.Ok(ContainerKind.WebM, "opus", sampleRate, channels);
                }

                return SniffResult.Rejected((docType == "webm" ? "WebM " : "Matroska ") + (codecId ?? "?"));
            }
        }

        return SniffResult.Damaged("в Matroska нет звуковой дорожки");
    }

    private static int ReadAtMost(Stream stream, Span<byte> buffer)
    {
        var total = 0;
        while (total < buffer.Length)
        {
            var read = stream.Read(buffer[total..]);
            if (read == 0)
            {
                break;
            }

            total += read;
        }

        return total;
    }

    private readonly record struct EbmlElement(long Id, long DataStart, long DataEnd);

    private sealed class EbmlReader
    {
        private readonly Stream _stream;

        public EbmlReader(Stream stream)
        {
            _stream = stream;
        }

        public EbmlElement? ReadElement()
        {
            var id = ReadVint(keepMarker: true);
            if (id is null)
            {
                return null;
            }

            var size = ReadVint(keepMarker: false, out var unknownSize);
            if (size is null)
            {
                return null;
            }

            var start = _stream.Position;
            var end = unknownSize ? _stream.Length : Math.Min(_stream.Length, start + size.Value);
            return new EbmlElement(id.Value, start, end);
        }

        public IEnumerable<EbmlElement> Children(EbmlElement parent)
        {
            var position = parent.DataStart;
            while (position < parent.DataEnd)
            {
                _stream.Position = position;
                if (ReadElement() is not { } child || child.DataEnd <= position)
                {
                    yield break;
                }

                yield return child;
                position = child.DataEnd;
            }
        }

        public string ReadString(EbmlElement element)
        {
            var bytes = ReadData(element, 256);
            return Encoding.UTF8.GetString(bytes).TrimEnd('\0');
        }

        public long ReadUnsigned(EbmlElement element)
        {
            long value = 0;
            foreach (var b in ReadData(element, 8))
            {
                value = value << 8 | b;
            }

            return value;
        }

        public double ReadFloat(EbmlElement element)
        {
            var bytes = ReadData(element, 8);
            return bytes.Length switch
            {
                4 => BinaryPrimitives.ReadSingleBigEndian(bytes),
                8 => BinaryPrimitives.ReadDoubleBigEndian(bytes),
                _ => 0,
            };
        }

        private byte[] ReadData(EbmlElement element, int max)
        {
            _stream.Position = element.DataStart;
            var buffer = new byte[(int)Math.Min(max, element.DataEnd - element.DataStart)];
            var read = ReadAtMost(_stream, buffer);
            return read == buffer.Length ? buffer : buffer[..read];
        }

        private long? ReadVint(bool keepMarker)
        {
            return ReadVint(keepMarker, out _);
        }

        private long? ReadVint(bool keepMarker, out bool allOnes)
        {
            allOnes = false;
            var first = _stream.ReadByte();
            if (first <= 0)
            {
                return null;
            }

            var length = 1;
            var mask = 0x80;
            while ((first & mask) == 0)
            {
                mask >>= 1;
                length++;
            }

            long value = keepMarker ? first : first & (mask - 1);
            var ones = (first & (mask - 1)) == mask - 1;
            for (var i = 1; i < length; i++)
            {
                var next = _stream.ReadByte();
                if (next < 0)
                {
                    return null;
                }

                ones &= next == 0xFF;
                value = value << 8 | (uint)next;
            }

            allOnes = !keepMarker && ones;
            return value;
        }
    }
}
