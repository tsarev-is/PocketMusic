using System.Buffers.Binary;
using System.Text;

namespace PocketMusic.Core.Acquisition;

/// <summary>
/// Turns a fragmented MP4 into a plain one. yt-dlp without ffmpeg writes an HLS stream with fMP4 segments as the init segment and
/// the segments end to end: the header says the track lasts 0 s, and the platform reads only the first fragment (about 10 s of a
/// track of minutes). The plain file has one sample table for the whole track, so every reader sees its real duration and can seek.
/// </summary>
public static class FragmentedMp4
{
    private const uint TfhdBaseDataOffset = 0x01, TfhdDescriptionIndex = 0x02, TfhdDuration = 0x08, TfhdSize = 0x10, TfhdFlags = 0x20;
    private const uint TrunDataOffset = 0x01, TrunFirstFlags = 0x04, TrunDuration = 0x100, TrunSize = 0x200, TrunFlags = 0x400, TrunOffset = 0x800;

    private readonly record struct Box(string Type, int Start, int Header, int End)
    {
        public int Body => Start + Header;
    }

    private sealed record Sample(int Offset, int Size, uint Duration, int CompositionOffset);

    /// <summary>
    /// Rewrites a fragmented MP4 of one track as a plain MP4 in place: the header first, then the samples in their order. A file that is
    /// not fragmented, or that this reader cannot follow, stays as it is.
    /// </summary>
    /// <param name="path">
    /// The file.
    /// </param>
    /// <returns>
    /// <see langword="true"/> when the file was rewritten.
    /// </returns>
    public static bool Flatten(string path)
    {
        var data = File.ReadAllBytes(path);
        if (Flatten(data) is not { } plain)
            return false;
        var temporary = path + ".flat";
        File.WriteAllBytes(temporary, plain);
        File.Move(temporary, path, overwrite: true);
        return true;
    }

    /// <summary>
    /// Rewrites a fragmented MP4 of one track as a plain MP4.
    /// </summary>
    /// <param name="data">
    /// The fragmented file.
    /// </param>
    /// <returns>
    /// The plain file, or <see langword="null"/> when the file is not a fragmented MP4 of one track this reader can follow.
    /// </returns>
    public static byte[]? Flatten(byte[] data)
    {
        try
        {
            return FlattenCore(data);
        }
        catch (Exception ex) when (ex is FormatException or ArgumentException or IndexOutOfRangeException or OverflowException)
        {
            return null;
        }
    }

    private static byte[]? FlattenCore(byte[] data)
    {
        var top = Children(data, 0, data.Length);
        if (top.FirstOrDefault(b => b.Type == "moov") is not { Type: "moov" } moov || !top.Any(b => b.Type == "moof"))
            return null;
        var moovChildren = Children(data, moov.Body, moov.End);
        var traks = moovChildren.Where(b => b.Type == "trak").ToList();
        if (traks.Count != 1 || moovChildren.FirstOrDefault(b => b.Type == "mvhd") is not { Type: "mvhd" } mvhd)
            return null;
        var trak = traks[0];
        var trakChildren = Children(data, trak.Body, trak.End);
        var tkhd = Find(trakChildren, "tkhd");
        var mdia = Find(trakChildren, "mdia");
        var mdiaChildren = Children(data, mdia.Body, mdia.End);
        var mdhd = Find(mdiaChildren, "mdhd");
        var minf = Find(mdiaChildren, "minf");
        var minfChildren = Children(data, minf.Body, minf.End);
        var stbl = Find(minfChildren, "stbl");
        var stblChildren = Children(data, stbl.Body, stbl.End);
        var stsd = Find(stblChildren, "stsd");
        // A header that already lists samples of its own is another kind of file.
        if (stblChildren.FirstOrDefault(b => b.Type == "stsz") is { Type: "stsz" } stsz && U32(data, stsz.Body + 8) != 0)
            return null;

        var trackId = U32(data, tkhd.Body + (data[tkhd.Body] == 1 ? 20 : 12));
        uint defaultDuration = 0, defaultSize = 0;
        if (moovChildren.FirstOrDefault(b => b.Type == "mvex") is { Type: "mvex" } mvex)
        {
            foreach (var trex in Children(data, mvex.Body, mvex.End).Where(b => b.Type == "trex" && U32(data, b.Body + 4) == trackId))
            {
                defaultDuration = U32(data, trex.Body + 12);
                defaultSize = U32(data, trex.Body + 16);
            }
        }

        var runs = new List<List<Sample>>();
        foreach (var moof in top.Where(b => b.Type == "moof"))
        {
            foreach (var traf in Children(data, moof.Body, moof.End).Where(b => b.Type == "traf"))
            {
                var parts = Children(data, traf.Body, traf.End);
                var tfhd = Find(parts, "tfhd");
                if (U32(data, tfhd.Body + 4) != trackId)
                    continue;
                var flags = U32(data, tfhd.Body) & 0xFFFFFF;
                var at = tfhd.Body + 8;
                long baseOffset = moof.Start;
                if ((flags & TfhdBaseDataOffset) != 0)
                {
                    baseOffset = checked((long)U64(data, at));
                    at += 8;
                }

                if ((flags & TfhdDescriptionIndex) != 0)
                    at += 4;
                var duration = defaultDuration;
                var size = defaultSize;
                if ((flags & TfhdDuration) != 0)
                {
                    duration = U32(data, at);
                    at += 4;
                }

                if ((flags & TfhdSize) != 0)
                    size = U32(data, at);
                long next = baseOffset;
                foreach (var trun in parts.Where(b => b.Type == "trun"))
                {
                    var (samples, end) = Run(data, trun, baseOffset, next, duration, size);
                    runs.Add(samples);
                    next = end;
                }
            }
        }

        var all = runs.SelectMany(r => r).ToList();
        if (all.Count == 0 || all.Any(s => s.Offset < 0 || s.Size < 0 || (long)s.Offset + s.Size > data.Length))
            return null;
        return Write(data, moovChildren, mvhd, trakChildren, mdiaChildren, mdhd, minfChildren, stsd, runs);
    }

    private static (List<Sample> Samples, long End) Run(byte[] data, Box trun, long baseOffset, long next, uint defaultDuration, uint defaultSize)
    {
        var version = data[trun.Body];
        var flags = U32(data, trun.Body) & 0xFFFFFF;
        var count = U32(data, trun.Body + 4);
        var at = trun.Body + 8;
        var offset = next;
        if ((flags & TrunDataOffset) != 0)
        {
            offset = baseOffset + (int)U32(data, at);
            at += 4;
        }

        if ((flags & TrunFirstFlags) != 0)
            at += 4;
        var samples = new List<Sample>((int)Math.Min(count, 1_000_000));
        for (var i = 0u; i < count; i++)
        {
            var duration = defaultDuration;
            var size = defaultSize;
            var composition = 0;
            if ((flags & TrunDuration) != 0)
            {
                duration = U32(data, at);
                at += 4;
            }

            if ((flags & TrunSize) != 0)
            {
                size = U32(data, at);
                at += 4;
            }

            if ((flags & TrunFlags) != 0)
                at += 4;
            if ((flags & TrunOffset) != 0)
            {
                // Unsigned in version 0, signed in version 1: the same bits.
                composition = (int)U32(data, at);
                at += 4;
            }

            if (at > trun.End)
                throw new FormatException("The run is longer than its box.");
            samples.Add(new Sample(checked((int)offset), checked((int)size), duration, composition));
            offset += size;
        }

        return (samples, offset);
    }

    private static byte[] Write(byte[] data, List<Box> moovChildren, Box mvhd, List<Box> trakChildren, List<Box> mdiaChildren, Box mdhd,
        List<Box> minfChildren, Box stsd, List<List<Sample>> runs)
    {
        var samples = runs.SelectMany(r => r).ToList();
        var mediaDuration = samples.Aggregate(0UL, (sum, s) => sum + s.Duration);
        var mediaScale = data[mdhd.Body] == 1 ? U32(data, mdhd.Body + 20) : U32(data, mdhd.Body + 12);
        var movieScale = data[mvhd.Body] == 1 ? U32(data, mvhd.Body + 20) : U32(data, mvhd.Body + 12);
        if (mediaScale == 0 || movieScale == 0)
            throw new FormatException("A time scale is zero.");
        var movieDuration = mediaDuration * movieScale / mediaScale;
        var payload = samples.Aggregate(0L, (sum, s) => sum + s.Size);

        var ftyp = Bytes("ftyp", Concat(Encoding.ASCII.GetBytes("M4A "), U32Bytes(0), Encoding.ASCII.GetBytes("M4A mp42isom")));
        byte[] Moov(bool wide, long mdatData)
        {
            var stsc = new List<(uint First, uint Count)>();
            var stco = new List<long>();
            long position = mdatData;
            foreach (var run in runs.Where(r => r.Count > 0))
            {
                stco.Add(position);
                position += run.Sum(s => (long)s.Size);
                if (stsc.Count == 0 || stsc[^1].Count != run.Count)
                    stsc.Add(((uint)stco.Count, (uint)run.Count));
            }

            var table = Concat(
                data[stsd.Start..stsd.End],
                Stts(samples),
                samples.Any(s => s.CompositionOffset != 0) ? Ctts(samples) : [],
                Full("stsc", 0, 0, Concat([U32Bytes((uint)stsc.Count), .. stsc.Select(e => Concat(U32Bytes(e.First), U32Bytes(e.Count), U32Bytes(1)))])),
                Full("stsz", 0, 0, Concat([U32Bytes(0), U32Bytes((uint)samples.Count), .. samples.Select(s => U32Bytes((uint)s.Size))])),
                wide
                    ? Full("co64", 0, 0, Concat([U32Bytes((uint)stco.Count), .. stco.Select(o => U64Bytes((ulong)o))]))
                    : Full("stco", 0, 0, Concat([U32Bytes((uint)stco.Count), .. stco.Select(o => U32Bytes((uint)o))])));
            var minfBody = Concat([.. minfChildren.Select(b => b.Type == "stbl" ? Bytes("stbl", table) : data[b.Start..b.End])]);
            var mdiaBody = Concat([.. mdiaChildren.Select(b => b.Type switch
            {
                "mdhd" => WithDuration(data, b, mediaDuration),
                "minf" => Bytes("minf", minfBody),
                _ => data[b.Start..b.End],
            })]);
            var trakBody = Concat([.. trakChildren.Select(b => b.Type switch
            {
                "tkhd" => WithDuration(data, b, movieDuration),
                "mdia" => Bytes("mdia", mdiaBody),
                "edts" => Edits(data, b, movieDuration),
                _ => data[b.Start..b.End],
            })]);
            var moovBody = Concat([.. moovChildren.Where(b => b.Type != "mvex").Select(b => b.Type switch
            {
                "mvhd" => WithDuration(data, b, movieDuration),
                "trak" => Bytes("trak", trakBody),
                _ => data[b.Start..b.End],
            })]);
            return Bytes("moov", moovBody);
        }

        var wideOffsets = ftyp.Length + payload + 1024L * 1024 > uint.MaxValue;
        var mdatHeader = payload + 8 > uint.MaxValue ? 16 : 8;
        // The size of the header does not depend on the offsets it lists: a first pass gives it.
        var header = Moov(wideOffsets, 0);
        var mdatData = (long)ftyp.Length + header.Length + mdatHeader;
        header = Moov(wideOffsets, mdatData);

        using var output = new MemoryStream(checked((int)(mdatData + payload)));
        output.Write(ftyp);
        output.Write(header);
        if (mdatHeader == 16)
        {
            output.Write(U32Bytes(1));
            output.Write(Encoding.ASCII.GetBytes("mdat"));
            output.Write(U64Bytes((ulong)(payload + 16)));
        }
        else
        {
            output.Write(U32Bytes((uint)(payload + 8)));
            output.Write(Encoding.ASCII.GetBytes("mdat"));
        }

        foreach (var sample in samples)
            output.Write(data, sample.Offset, sample.Size);
        return output.ToArray();
    }

    private static byte[] Stts(List<Sample> samples)
    {
        var entries = new List<(uint Count, uint Duration)>();
        foreach (var sample in samples)
        {
            if (entries.Count > 0 && entries[^1].Duration == sample.Duration)
                entries[^1] = (entries[^1].Count + 1, sample.Duration);
            else
                entries.Add((1, sample.Duration));
        }

        return Full("stts", 0, 0, Concat([U32Bytes((uint)entries.Count), .. entries.Select(e => Concat(U32Bytes(e.Count), U32Bytes(e.Duration)))]));
    }

    private static byte[] Ctts(List<Sample> samples)
    {
        var entries = new List<(uint Count, int Offset)>();
        foreach (var sample in samples)
        {
            if (entries.Count > 0 && entries[^1].Offset == sample.CompositionOffset)
                entries[^1] = (entries[^1].Count + 1, sample.CompositionOffset);
            else
                entries.Add((1, sample.CompositionOffset));
        }

        return Full("ctts", 1, 0, Concat([U32Bytes((uint)entries.Count), .. entries.Select(e => Concat(U32Bytes(e.Count), U32Bytes((uint)e.Offset)))]));
    }

    // The duration field of mvhd, tkhd or mdhd, in place; version 0 becomes version 1 when the duration does not fit.
    private static byte[] WithDuration(byte[] data, Box box, ulong duration)
    {
        var copy = data[box.Start..box.End];
        var body = box.Header;
        var version = copy[body];
        // After the version and flags: two times (4 or 8 bytes each), then the time scale (mvhd, mdhd) or the track ID and a reserved
        // field (tkhd).
        var at = body + 4 + (version == 1 ? 16 : 8) + (box.Type == "tkhd" ? 8 : 4);
        if (version == 1)
        {
            BinaryPrimitives.WriteUInt64BigEndian(copy.AsSpan(at), duration);
            return copy;
        }

        if (duration <= uint.MaxValue)
        {
            BinaryPrimitives.WriteUInt32BigEndian(copy.AsSpan(at), (uint)duration);
            return copy;
        }

        throw new FormatException("The duration needs a header of version 1.");
    }

    // An edit list of one edit that played «the whole track» (duration 0) plays the whole track by its length now.
    private static byte[] Edits(byte[] data, Box edts, ulong movieDuration)
    {
        var copy = data[edts.Start..edts.End];
        foreach (var elst in Children(data, edts.Body, edts.End).Where(b => b.Type == "elst"))
        {
            var at = elst.Body - edts.Start;
            var version = copy[at];
            if (U32(copy, at + 4) != 1)
                continue;
            if (version == 1)
            {
                if (BinaryPrimitives.ReadUInt64BigEndian(copy.AsSpan(at + 8)) == 0)
                    BinaryPrimitives.WriteUInt64BigEndian(copy.AsSpan(at + 8), movieDuration);
            }
            else if (U32(copy, at + 8) == 0 && movieDuration <= uint.MaxValue)
            {
                BinaryPrimitives.WriteUInt32BigEndian(copy.AsSpan(at + 8), (uint)movieDuration);
            }
        }

        return copy;
    }

    private static List<Box> Children(byte[] data, int start, int end)
    {
        var boxes = new List<Box>();
        var at = start;
        while (at + 8 <= end)
        {
            long size = U32(data, at);
            var header = 8;
            if (size == 1)
            {
                size = checked((long)U64(data, at + 8));
                header = 16;
            }
            else if (size == 0)
            {
                size = end - at;
            }

            if (size < header || at + size > end)
                throw new FormatException("A box runs past its parent.");
            boxes.Add(new Box(Encoding.ASCII.GetString(data, at + 4, 4), at, header, checked((int)(at + size))));
            at = checked((int)(at + size));
        }

        return boxes;
    }

    private static Box Find(List<Box> boxes, string type)
    {
        foreach (var box in boxes)
        {
            if (box.Type == type)
                return box;
        }

        throw new FormatException("No " + type + ".");
    }

    private static uint U32(byte[] data, int at) => BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(at, 4));

    private static ulong U64(byte[] data, int at) => BinaryPrimitives.ReadUInt64BigEndian(data.AsSpan(at, 8));

    private static byte[] U32Bytes(uint value)
    {
        var bytes = new byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(bytes, value);
        return bytes;
    }

    private static byte[] U64Bytes(ulong value)
    {
        var bytes = new byte[8];
        BinaryPrimitives.WriteUInt64BigEndian(bytes, value);
        return bytes;
    }

    private static byte[] Bytes(string type, byte[] body) => Concat(U32Bytes(checked((uint)(body.Length + 8))), Encoding.ASCII.GetBytes(type), body);

    private static byte[] Full(string type, byte version, uint flags, byte[] body) =>
        Bytes(type, Concat(U32Bytes(((uint)version << 24) | flags), body));

    private static byte[] Concat(params byte[][] parts)
    {
        var result = new byte[parts.Sum(p => p.Length)];
        var at = 0;
        foreach (var part in parts)
        {
            part.CopyTo(result, at);
            at += part.Length;
        }

        return result;
    }
}
