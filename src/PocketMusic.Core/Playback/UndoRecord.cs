using System.Collections.Immutable;

namespace PocketMusic.Core.Playback;

public sealed record UndoRecord
{
    public Guid Token { get; } = Guid.NewGuid();
    internal bool? PreviousPlayIntent { get; private init; }
    internal PlaybackQueue? Original { get; private init; }
    internal bool Ended { get; private init; }
    private long PositionMs { get; init; }
    private ImmutableArray<long> Added { get; init; } = [];
    private ImmutableArray<QueueEntry> Removed { get; init; } = [];
    private ImmutableArray<QueueEntry> SourceOrder { get; init; } = [];
    private long? Left { get; init; }
    private long? Right { get; init; }
    private int Offset { get; init; }
    private bool RestoreStop { get; init; }
    private bool StopAfterCurrent { get; init; }

    public static UndoRecord Replace(PlaybackQueue queue, long positionMs, bool? wantsPlayback = null, bool ended = false)
        => new() { Original = queue, PositionMs = positionMs, PreviousPlayIntent = wantsPlayback, Ended = ended };

    public static UndoRecord Insert(ImmutableArray<long> added, bool stopAfterCurrent)
        => new() { Added = added, RestoreStop = true, StopAfterCurrent = stopAfterCurrent };

    public static UndoRecord Remove(PlaybackQueue queue, int index, int count = 1, bool clear = false)
        => new()
        {
            Removed = queue.Entries.Slice(index, count),
            Left = index > 0 ? queue.Entries[index - 1].EntryId : null,
            Right = index + count < queue.Entries.Length ? queue.Entries[index + count].EntryId : null,
            Offset = index,
            RestoreStop = clear,
            StopAfterCurrent = queue.StopAfterCurrent
        };

    public static UndoRecord Move(PlaybackQueue queue, int index)
        => Remove(queue, index) with
        {
            Added = [queue.Entries[index].EntryId],
            SourceOrder = queue.Entries
        };

    public (PlaybackQueue Queue, long? PositionMs) Apply(PlaybackQueue queue)
    {
        if (Original is not null)
            return (Original with { LastEntryId = Math.Max(Original.LastEntryId, queue.LastEntryId) }, PositionMs);

        var currentId = queue.Current?.EntryId ?? 0;
        var added = Added.ToHashSet();
        var entries = queue.Entries.Where(entry => !added.Contains(entry.EntryId)).ToImmutableArray();
        if (!SourceOrder.IsEmpty)
        {
            var original = SourceOrder.ToDictionary(entry => entry.EntryId);
            entries = entries.Select(entry => original.TryGetValue(entry.EntryId, out var previous)
                ? previous : entry).ToImmutableArray();
        }

        var leftIndex = Left is { } left ? entries.FindIndex(left) : -1;
        var rightIndex = Right is { } right ? entries.FindIndex(right) : -1;
        var insertAt = leftIndex >= 0 ? leftIndex + 1 : rightIndex >= 0 ? rightIndex : Math.Min(Offset, entries.Length);
        entries = entries.InsertRange(insertAt, Removed);
        if (added.Contains(currentId) && Removed.IsEmpty)
        {
            var next = queue.Upcoming.FirstOrDefault(entry => !added.Contains(entry.EntryId))
                ?? queue.History.LastOrDefault(entry => !added.Contains(entry.EntryId));
            currentId = next?.EntryId ?? 0;
        }

        return (queue.RestoreEntries(entries, currentId, RestoreStop ? StopAfterCurrent : queue.StopAfterCurrent), null);
    }
}

internal static class QueueEntries
{
    public static int FindIndex(this ImmutableArray<QueueEntry> entries, long entryId)
    {
        for (var index = 0; index < entries.Length; index++)
        {
            if (entries[index].EntryId == entryId)
                return index;
        }

        return -1;
    }
}
