namespace PocketMusic.Desktop.Playback;

/// <summary>
/// The parts of a stream that are here. Not safe for several threads.
/// </summary>
internal sealed class ByteRanges
{
    // In their order; two of them never touch.
    private readonly List<(long Start, long End)> _parts = [];

    /// <summary>
    /// The parts from the first to the last; the end is not a part of them.
    /// </summary>
    public IReadOnlyList<(long Start, long End)> Parts => _parts;

    /// <summary>
    /// How many bytes are here.
    /// </summary>
    public long Total => _parts.Sum(part => part.End - part.Start);

    /// <summary>
    /// Adds a part, which may lie over others.
    /// </summary>
    /// <param name="start">
    /// Its first byte.
    /// </param>
    /// <param name="end">
    /// The byte after its last one.
    /// </param>
    /// <returns>
    /// How many bytes were not here before.
    /// </returns>
    public long Add(long start, long end)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(start);
        if (end <= start)
            return 0;
        var added = end - start;
        var from = _parts.FindIndex(part => part.End >= start);
        if (from < 0)
            from = _parts.Count;
        var to = from;
        var (first, last) = (start, end);
        for (; to < _parts.Count && _parts[to].Start <= end; to++)
        {
            var part = _parts[to];
            added -= Math.Max(0, Math.Min(end, part.End) - Math.Max(start, part.Start));
            (first, last) = (Math.Min(first, part.Start), Math.Max(last, part.End));
        }

        _parts.RemoveRange(from, to - from);
        _parts.Insert(from, (first, last));
        return added;
    }

    /// <summary>
    /// How much is here from a position on without a gap.
    /// </summary>
    /// <param name="position">
    /// The position.
    /// </param>
    /// <returns>
    /// The bytes; 0 when the one at the position is missing.
    /// </returns>
    public long From(long position)
    {
        foreach (var (start, end) in _parts)
        {
            if (position < start)
                break;
            if (position < end)
                return end - position;
        }

        return 0;
    }
}
