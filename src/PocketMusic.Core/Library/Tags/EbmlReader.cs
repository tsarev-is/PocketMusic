using System.Buffers.Binary;
using System.Text;

namespace PocketMusic.Core.Library.Tags;

internal readonly record struct EbmlElement(uint Id, long Start, long DataStart, long DataEnd, bool UnknownSize);

/// <summary>
/// Reads EBML headers and small values. Sniffing can read a truncated segment's header, while integrity checks pass an exact bound.
/// </summary>
internal sealed class EbmlReader(Stream stream)
{
    internal long Position { get => stream.Position; set => stream.Position = value; }
    internal long Length => stream.Length;

    internal EbmlElement? ReadElement(long? bound = null)
    {
        var limit = bound ?? Length;
        var start = Position;
        if (ReadVint(limit, isSize: false, out _) is not { } id ||
            ReadVint(limit, isSize: true, out var unknownSize) is not { } size)
            return null;

        var data = Position;
        var remaining = limit - data;
        if (!unknownSize && size > remaining && bound.HasValue) return null;
        return new((uint)id, start, data, unknownSize ? limit : data + Math.Min(size, remaining), unknownSize);
    }

    internal IEnumerable<EbmlElement> Children(EbmlElement parent)
    {
        var position = parent.DataStart;
        while (position < parent.DataEnd)
        {
            Position = position;
            if (ReadElement() is not { } child) yield break;
            yield return child;
            position = child.DataEnd;
        }
    }

    internal string ReadString(EbmlElement element)
    {
        Span<byte> bytes = stackalloc byte[256];
        return Encoding.UTF8.GetString(bytes[..ReadData(element, bytes)]).TrimEnd('\0');
    }

    internal long ReadUnsigned(EbmlElement element)
    {
        Span<byte> bytes = stackalloc byte[8];
        var length = ReadData(element, bytes);
        long value = 0;
        foreach (var b in bytes[..length])
            value = (value << 8) | b;
        return value;
    }

    internal double ReadFloat(EbmlElement element)
    {
        Span<byte> bytes = stackalloc byte[8];
        return ReadData(element, bytes) switch
        {
            4 => BinaryPrimitives.ReadSingleBigEndian(bytes),
            8 => BinaryPrimitives.ReadDoubleBigEndian(bytes),
            _ => 0,
        };
    }

    private int ReadData(EbmlElement element, Span<byte> buffer)
    {
        Position = element.DataStart;
        var length = (int)Math.Min(buffer.Length, element.DataEnd - element.DataStart);
        return stream.ReadAtLeast(buffer[..length], length, throwOnEndOfStream: false);
    }

    private long? ReadVint(long limit, bool isSize, out bool unknown)
    {
        unknown = false;
        int first = ReadByte(limit);
        if (first <= 0) return null;

        var width = 1;
        var mask = 0x80;
        while ((first & mask) == 0)
        {
            mask >>= 1;
            width++;
        }
        if (!isSize && width > 4) return null;

        long value = isSize ? first & (mask - 1) : first;
        for (var i = 1; i < width; i++)
        {
            int next = ReadByte(limit);
            if (next < 0) return null;
            value = (value << 8) | (byte)next;
        }
        unknown = isSize && value == (1L << (7 * width)) - 1;
        return value;
    }

    private int ReadByte(long limit) => Position < limit ? stream.ReadByte() : -1;
}
