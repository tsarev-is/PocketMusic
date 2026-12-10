using System.Buffers.Binary;

namespace PocketMusic.Core.Library.Tags;

/// <summary>
/// Checks the segment and its seek references without reading or decoding audio blocks.
/// </summary>
internal static class MatroskaIndex
{
    private const uint Header = 0x1A45DFA3, Segment = 0x18538067, SeekHead = 0x114D9B74,
        SegmentInfo = 0x1549A966, Cluster = 0x1F43B675, Cues = 0x1C53BB6B,
        Tracks = 0x1654AE6B, Attachments = 0x1941A469, Chapters = 0x1043A770, Tags = 0x1254C367;

    internal static bool HasHeader(Stream stream)
    {
        stream.Position = 0;
        Span<byte> header = stackalloc byte[4];
        return stream.ReadAtLeast(header, header.Length, throwOnEndOfStream: false) == header.Length
            && BinaryPrimitives.ReadUInt32BigEndian(header) == Header;
    }

    internal static bool IsIntact(Stream stream, CancellationToken token = default)
    {
        try
        {
            var reader = new EbmlReader(stream);
            var segment = ReadSegment(reader);
            var positions = new Dictionary<long, uint>();
            var references = new List<(long Offset, uint Id)>();
            foreach (var element in Children(reader, segment, token))
            {
                positions.Add(element.Start - segment.DataStart, element.Id);
                if (element.Id == SeekHead)
                {
                    foreach (var seek in Children(reader, element, token).Where(e => e.Id == 0x4DBB))
                    {
                        ReadReference(reader, seek, 0x53AC, 0x53AB, 0, references, token);
                    }
                }
                else if (element.Id == Cues)
                {
                    foreach (var cue in Children(reader, element, token).Where(e => e.Id == 0xBB))
                    foreach (var track in Children(reader, cue, token).Where(e => e.Id == 0xB7))
                    {
                        ReadReference(reader, track, 0xF1, null, Cluster, references, token);
                    }
                }
            }

            return positions.ContainsValue(Cluster)
                && references.All(r => positions.TryGetValue(r.Offset, out var actual) && actual == r.Id);
        }
        catch (InvalidDataException)
        {
            return false;
        }
    }

    internal static int AverageBitrateKbps(long size, long durationMs) =>
        (int)Math.Min(int.MaxValue, Math.Round(8.0 * size / durationMs));

    internal static long? DurationMs(Stream stream)
    {
        try
        {
            var reader = new EbmlReader(stream);
            var segment = ReadSegment(reader);
            foreach (var element in Children(reader, segment, default))
            {
                if (element.Id == Cluster) break;
                if (element.Id != SegmentInfo) continue;

                long scale = 1_000_000;
                double duration = 0;
                foreach (var child in Children(reader, element, default))
                {
                    if (child.Id == 0x2AD7B1) scale = ReadUInt(reader, child);
                    if (child.Id == 0x4489 && child.DataEnd - child.DataStart is 4 or 8)
                        duration = reader.ReadFloat(child);
                }

                double milliseconds = duration * scale / 1_000_000;
                return milliseconds is >= 1 and < long.MaxValue ? (long)Math.Round(milliseconds) : null;
            }
        }
        catch (InvalidDataException)
        {
            // Previous downloads can still play from the beginning with a damaged segment.
        }
        return null;
    }

    private static void ReadReference(EbmlReader reader, EbmlElement entry, uint offsetId, uint? targetId, uint expected,
        List<(long Offset, uint Id)> references, CancellationToken token)
    {
        long? offset = null;
        foreach (var child in Children(reader, entry, token))
        {
            if (child.Id == offsetId)
            {
                if (offset.HasValue) throw new InvalidDataException();
                offset = ReadUInt(reader, child);
            }
            if (child.Id == targetId)
            {
                if (expected != 0 || child.DataEnd - child.DataStart > 4) throw new InvalidDataException();
                expected = (uint)ReadUInt(reader, child);
            }
        }

        if (offset is null || expected == 0) throw new InvalidDataException();
        references.Add((offset.Value, expected));
    }

    private static EbmlElement ReadSegment(EbmlReader reader)
    {
        reader.Position = 0;
        var header = ReadElement(reader, reader.Length);
        if (header.Id != Header || header.UnknownSize) throw new InvalidDataException();

        reader.Position = header.DataEnd;
        var segment = ReadElement(reader, reader.Length);
        if (segment.Id != Segment || segment.DataEnd != reader.Length) throw new InvalidDataException();
        return segment;
    }

    private static IEnumerable<EbmlElement> Children(EbmlReader reader, EbmlElement parent, CancellationToken token)
    {
        var next = parent.DataStart;
        while (next < parent.DataEnd)
        {
            token.ThrowIfCancellationRequested();
            reader.Position = next;
            var child = ReadElement(reader, parent.DataEnd);
            if (child.UnknownSize)
            {
                if (parent.Id != Segment || child.Id != Cluster) throw new InvalidDataException();

                // A live-muxed cluster ends at the next segment-level element, or at EOF.
                var end = child.DataStart;
                while (end < parent.DataEnd)
                {
                    token.ThrowIfCancellationRequested();
                    reader.Position = end;
                    var nested = ReadElement(reader, parent.DataEnd);
                    if (nested.Id is Cluster or SeekHead or SegmentInfo or Cues or Tracks or Attachments or Chapters or Tags) break;
                    if (nested.UnknownSize || nested.Id is Header or Segment) throw new InvalidDataException();
                    end = nested.DataEnd;
                }
                child = child with { DataEnd = end };
            }
            if (child.Id is Header or Segment) throw new InvalidDataException();
            next = child.DataEnd;
            yield return child;
        }
    }

    private static EbmlElement ReadElement(EbmlReader reader, long bound) =>
        reader.ReadElement(bound) ?? throw new InvalidDataException();

    private static long ReadUInt(EbmlReader reader, EbmlElement element)
    {
        if (element.DataEnd - element.DataStart is < 1 or > 8) throw new InvalidDataException();
        var value = reader.ReadUnsigned(element);
        return value >= 0 ? value : throw new InvalidDataException();
    }
}
