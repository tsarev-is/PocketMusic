namespace PocketMusic.Core.Playback.Journal;

/// <summary>
/// Accumulates unique played segments <c>[StartMs, EndMs)</c> of a single listening event so that replayed sections
/// after seeking backward are counted once and skipped sections after seeking forward are omitted.
/// </summary>
public sealed class PlayedIntervals
{
    private readonly List<(long StartMs, long EndMs)> _segments = [];
    private long _anchorMs;

    /// <summary>
    /// Creates an interval tracker starting at <paramref name="initialPositionMs"/>.
    /// </summary>
    /// <param name="initialPositionMs">
    /// Track position in milliseconds where playback began.
    /// </param>
    public PlayedIntervals(long initialPositionMs = 0)
    {
        var clamped = Math.Max(0, initialPositionMs);
        _anchorMs = clamped;
        MaxPositionMs = clamped;
    }

    /// <summary>
    /// Total length in milliseconds of all unique played intervals after merging overlaps.
    /// </summary>
    public long PlayedMs
    {
        get
        {
            long sum = 0;
            foreach (var (start, end) in _segments)
            {
                sum += end - start;
            }

            return sum;
        }
    }

    /// <summary>
    /// Greatest track position reached during this event in milliseconds.
    /// </summary>
    public long MaxPositionMs { get; private set; }

    /// <summary>
    /// Current anchor position in milliseconds.
    /// </summary>
    public long CurrentAnchorMs => _anchorMs;

    /// <summary>
    /// Merged disjoint half-open intervals <c>[StartMs, EndMs)</c> in ascending order.
    /// </summary>
    public IReadOnlyList<(long StartMs, long EndMs)> Segments => _segments;

    /// <summary>
    /// Records an observed playback position tick. Continuous forward steps within
    /// <see cref="JournalTuning.MaxContinuousStepMs"/> add <c>[last, current)</c>; larger jumps or backward jumps start
    /// a new anchor without counting the gap.
    /// </summary>
    /// <param name="positionMs">
    /// Observed track position in milliseconds.
    /// </param>
    public void AdvanceTo(long positionMs)
    {
        var clamped = Math.Max(0, positionMs);
        var delta = clamped - _anchorMs;
        if (delta > 0 && delta <= JournalTuning.MaxContinuousStepMs)
        {
            Merge(_anchorMs, clamped);
        }

        if (clamped > MaxPositionMs)
        {
            MaxPositionMs = clamped;
        }

        _anchorMs = clamped;
    }

    /// <summary>
    /// Records an explicit seek from <paramref name="fromPositionMs"/> to <paramref name="toPositionMs"/>.
    /// When <paramref name="wasPlaying"/> is <see langword="true"/>, any continuous playback up to
    /// <paramref name="fromPositionMs"/> is captured first before moving the anchor to <paramref name="toPositionMs"/>.
    /// </summary>
    /// <param name="fromPositionMs">
    /// Position immediately before the seek.
    /// </param>
    /// <param name="toPositionMs">
    /// Destination position after the seek.
    /// </param>
    /// <param name="wasPlaying">
    /// Whether sound was playing immediately before the seek.
    /// </param>
    public void Seek(long fromPositionMs, long toPositionMs, bool wasPlaying = true)
    {
        if (wasPlaying)
        {
            AdvanceTo(fromPositionMs);
        }

        ResetAnchor(toPositionMs);
    }

    /// <summary>
    /// Moves the playback anchor without adding a played interval (used on resume or seek while paused).
    /// </summary>
    /// <param name="positionMs">
    /// New anchor position in milliseconds.
    /// </param>
    public void ResetAnchor(long positionMs)
    {
        var clamped = Math.Max(0, positionMs);
        _anchorMs = clamped;
        if (clamped > MaxPositionMs)
        {
            MaxPositionMs = clamped;
        }
    }

    private void Merge(long start, long end)
    {
        if (end <= start)
        {
            return;
        }

        var index = 0;
        while (index < _segments.Count && _segments[index].EndMs < start)
        {
            index++;
        }

        var mergedStart = start;
        var mergedEnd = end;
        var removeCount = 0;
        while (index + removeCount < _segments.Count && _segments[index + removeCount].StartMs <= mergedEnd)
        {
            mergedStart = Math.Min(mergedStart, _segments[index + removeCount].StartMs);
            mergedEnd = Math.Max(mergedEnd, _segments[index + removeCount].EndMs);
            removeCount++;
        }

        if (removeCount > 0)
        {
            _segments.RemoveRange(index, removeCount);
        }

        _segments.Insert(index, (mergedStart, mergedEnd));
    }
}
