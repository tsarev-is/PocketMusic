using System.Collections.Immutable;

namespace PocketMusic.Core.Playback;

/// <summary>
/// An immutable playback order with history, a current entry and upcoming tracks.
/// </summary>
public sealed record PlaybackQueue
{
    internal long LastEntryId { get; init; }

    /// <summary>
    /// Gets a queue with no entries selected.
    /// </summary>
    public static PlaybackQueue Empty { get; } = new();
    /// <summary>
    /// Gets the ordered queue entries, including history.
    /// </summary>
    public ImmutableArray<QueueEntry> Entries { get; init; } = [];
    /// <summary>
    /// Gets the index of the selected entry, or minus one for an empty queue.
    /// </summary>
    public int CurrentIndex { get; init; } = -1;
    /// <summary>
    /// Gets the context that supplied the source part of the queue.
    /// </summary>
    public QueueSource? Source { get; init; }
    /// <summary>
    /// Indicates whether the source remainder is shuffled.
    /// </summary>
    public bool Shuffle { get; init; }
    /// <summary>
    /// Gets the seed used to create the current shuffle order.
    /// </summary>
    public int ShuffleSeed { get; init; }
    /// <summary>
    /// Gets the automatic repeat mode.
    /// </summary>
    public RepeatMode Repeat { get; init; }
    /// <summary>
    /// Indicates that clearing the upcoming entries should stop the current pass.
    /// </summary>
    public bool StopAfterCurrent { get; init; }
    /// <summary>
    /// Entry ID of a one-shot user selection override for the active occurrence, cleared when advancing or repeating.
    /// </summary>
    public long? UserSelectedEntryId { get; init; }

    /// <summary>
    /// Gets the selected entry, applying any active one-shot user initiator override for the current occurrence.
    /// </summary>
    public QueueEntry? Current
    {
        get
        {
            if (CurrentIndex < 0)
                return null;

            var current = Entries[CurrentIndex];
            return UserSelectedEntryId == current.EntryId
                ? current with { Origin = current.EffectiveOrigin with { InitiatedBy = PlaybackInitiator.User } }
                : current;
        }
    }
    /// <summary>
    /// Gets entries preceding the current track in queue order.
    /// </summary>
    public IEnumerable<QueueEntry> History => Entries.Take(CurrentIndex);
    /// <summary>
    /// Gets entries after the current track in queue order.
    /// </summary>
    public IEnumerable<QueueEntry> Upcoming => Entries.Skip(CurrentIndex + 1);
    internal bool RepeatsSingleEntry => Repeat == RepeatMode.All && Entries.Length == 1;
    /// <summary>
    /// Indicates that the queue has a current entry to include in a playlist.
    /// </summary>
    public bool CanSave => Current is not null;
    /// <summary>
    /// Checks whether this index can move toward the current entry.
    /// </summary>
    public bool CanMoveUp(int index) => index > CurrentIndex + 1 && index < Entries.Length;
    /// <summary>
    /// Checks whether this index can move away from the current entry.
    /// </summary>
    public bool CanMoveDown(int index) => index > CurrentIndex && index < Entries.Length - 1;

    /// <summary>
    /// Finds an occurrence by entry ID or returns minus one.
    /// </summary>
    public int IndexOf(long entryId)
    {
        for (var index = 0; index < Entries.Length; index++)
        {
            if (Entries[index].EntryId == entryId)
                return index;
        }

        return -1;
    }

    /// <summary>
    /// Starts a different source at the selected track, retaining manual upcoming entries unless replacing.
    /// </summary>
    public PlaybackQueue Start(QueueContext context, IReadOnlySet<long> excluded, bool replace, int seed)
    {
        if (context.StartIndex < 0 || context.StartIndex >= context.TrackIds.Count ||
            excluded.Contains(context.TrackIds[context.StartIndex]))
            return this;

        var surfaceType = string.IsNullOrWhiteSpace(context.OriginSurface)
            ? (string.IsNullOrWhiteSpace(context.Source.Type) ? PlaybackSurfaces.Tracks : context.Source.Type)
            : context.OriginSurface;
        var autoOrigin = new QueueOrigin(surfaceType, context.Source.Id, PlaybackInitiator.Auto);
        var sourceIndices = context.SourceIndices;
        var lastId = LastEntryId;
        var entries = context.TrackIds
            .Select((track, index) => (
                track,
                sourceIndex: sourceIndices is not null && index < sourceIndices.Count ? sourceIndices[index] : index,
                origin: autoOrigin with
                {
                    ExposureId = context.ExposureIds is { } exposures && index < exposures.Count ? exposures[index] : null,
                    ListId = context.ListId,
                    ListRow = context.ListId is not null && context.ListRows is { } rows && index < rows.Count ? rows[index] : null,
                }))
            .Where(item => !excluded.Contains(item.track))
            .Select(item => new QueueEntry(++lastId, item.track, QueuePart.Source, item.sourceIndex, item.origin))
            .ToArray();
        var expectedSourceIndex = sourceIndices is not null && context.StartIndex < sourceIndices.Count
            ? sourceIndices[context.StartIndex]
            : context.StartIndex;
        var current = Array.FindIndex(entries, e => e.SourceIndex == expectedSourceIndex);
        var manual = replace ? [] : Upcoming.Where(e => e.Part == QueuePart.Manual).ToArray();
        long? userSelectedEntryId = null;
        if (context.Shuffle)
        {
            // A shuffle launch includes the entire context in its first pass.
            Permute(entries.AsSpan(), seed);
            current = 0;
        }
        else
        {
            userSelectedEntryId = entries[current].EntryId;
            if (Shuffle)
                Permute(entries.AsSpan(current + 1), seed);
        }

        return this with
        {
            Entries = [.. entries.Take(current + 1), .. manual, .. entries.Skip(current + 1)],
            CurrentIndex = current,
            LastEntryId = lastId,
            Source = context.Source,
            Shuffle = Shuffle || context.Shuffle,
            ShuffleSeed = seed,
            StopAfterCurrent = false,
            UserSelectedEntryId = userSelectedEntryId
        };
    }

    /// <summary>
    /// Inserts an ordered block of manual entries and returns their new IDs.
    /// </summary>
    public PlaybackQueue Insert(IReadOnlyList<long> tracks, bool next, out ImmutableArray<long> added)
    {
        var lastId = LastEntryId;
        var block = tracks.Select(track => new QueueEntry(++lastId, track, QueuePart.Manual, Origin: QueueOrigin.Manual)).ToImmutableArray();
        added = block.Select(entry => entry.EntryId).ToImmutableArray();
        if (block.IsEmpty)
            return this;

        var offset = CurrentIndex + 1;
        if (!next)
            offset += Upcoming.TakeWhile(entry => entry.Part == QueuePart.Manual).Count();

        return this with
        {
            Entries = Entries.InsertRange(offset, block),
            LastEntryId = lastId,
            CurrentIndex = Math.Max(0, CurrentIndex),
            StopAfterCurrent = false
        };
    }

    /// <summary>
    /// Removes the entry at the given index if it is outside the current slot.
    /// </summary>
    public PlaybackQueue RemoveAt(int index)
    {
        if (index < 0 || index >= Entries.Length || index == CurrentIndex)
            return this;

        return this with
        {
            Entries = Entries.RemoveAt(index),
            CurrentIndex = index < CurrentIndex ? CurrentIndex - 1 : CurrentIndex
        };
    }

    /// <summary>
    /// Removes upcoming occurrences of the supplied track IDs.
    /// </summary>
    public PlaybackQueue RemoveUpcoming(IReadOnlySet<long> tracks)
    {
        var entries = Entries.Take(CurrentIndex + 1)
            .Concat(Upcoming.Where(entry => !tracks.Contains(entry.TrackId))).ToImmutableArray();
        return entries.Length == Entries.Length ? this : this with { Entries = entries };
    }

    /// <summary>
    /// Moves an upcoming entry and adopts the destination part.
    /// </summary>
    public PlaybackQueue Move(int from, int to)
    {
        if (from <= CurrentIndex || to <= CurrentIndex || from >= Entries.Length || to >= Entries.Length || from == to)
            return this;

        var entry = Entries[from];
        var part = Entries[to].Part;
        var entries = Entries.RemoveAt(from).Insert(to, entry with { Part = part });
        if (part == QueuePart.Source && (!Shuffle || entry.Part != part))
        {
            // Preserve the rest of the original order when promoting a manual entry into a shuffled source.
            var source = entries.Where(e => e.Part == QueuePart.Source && e.EntryId != entry.EntryId)
                .OrderBy(e => e.SourceIndex).ToList();
            var neighbor = source.FindIndex(e => e.EntryId == Entries[to].EntryId);
            source.Insert(neighbor + (from < to ? 1 : 0), entries[to]);
            var indices = source.Select((e, i) => (e.EntryId, i)).ToDictionary(e => e.EntryId, e => e.i);
            entries = entries.Select(e => e.Part == QueuePart.Source ? e with { SourceIndex = indices[e.EntryId] } : e)
                .ToImmutableArray();
        }

        return this with { Entries = entries };
    }

    /// <summary>
    /// Clears upcoming entries while keeping the current track and history.
    /// </summary>
    public PlaybackQueue Clear()
    {
        return Current is null ? this : this with
        {
            Entries = Entries[..(CurrentIndex + 1)],
            StopAfterCurrent = true
        };
    }

    /// <summary>
    /// Selects a queue index and partitions its upcoming entries, optionally marking the selected entry as user-initiated.
    /// </summary>
    public PlaybackQueue Jump(int index, bool userSelected = false)
    {
        if (index < 0 || index >= Entries.Length)
            return this;

        return this with
        {
            CurrentIndex = index,
            Entries = index < CurrentIndex ? PartitionUpcoming(Entries, index) : Entries,
            StopAfterCurrent = false,
            UserSelectedEntryId = userSelected ? Entries[index].EntryId : null
        };
    }

    /// <summary>
    /// Changes the order of the source entries without changing queue membership.
    /// </summary>
    public PlaybackQueue SetShuffle(bool enabled, int seed)
    {
        if (enabled == Shuffle)
            return this;

        if (enabled)
        {
            var entries = Entries.ToArray();
            var sourceIndices = Enumerable.Range(CurrentIndex + 1, entries.Length - CurrentIndex - 1)
                .Where(index => entries[index].Part == QueuePart.Source).ToArray();
            var sourceEntries = sourceIndices.Select(index => entries[index]).ToArray();
            Permute(sourceEntries, seed);
            for (var index = 0; index < sourceIndices.Length; index++)
                entries[sourceIndices[index]] = sourceEntries[index];
            return this with { Entries = [.. entries], Shuffle = true, ShuffleSeed = seed };
        }

        if (Current is null)
            return this with { Shuffle = false };

        var rawCurrent = Entries[CurrentIndex];
        var sorted = Entries.Where(entry => entry.Part == QueuePart.Source).OrderBy(entry => entry.SourceIndex).ToArray();
        var sourceIndex = rawCurrent.Part == QueuePart.Source
            ? rawCurrent.SourceIndex
            : History.LastOrDefault(entry => entry.Part == QueuePart.Source)?.SourceIndex ?? -1;
        var before = sorted.Where(entry => entry.SourceIndex < sourceIndex ||
            (rawCurrent.Part == QueuePart.Manual && entry.SourceIndex == sourceIndex)).ToArray();
        var after = sorted.Where(entry => entry.SourceIndex > sourceIndex);
        var history = new List<QueueEntry>();
        var nextSource = 0;
        foreach (var entry in History)
        {
            if (entry.Part == QueuePart.Source)
            {
                if (nextSource < before.Length)
                    history.Add(before[nextSource++]);
            }
            else
            {
                history.Add(entry);
            }
        }

        history.AddRange(before.Skip(nextSource));
        return this with
        {
            Entries = [.. history, rawCurrent, .. Upcoming.Where(entry => entry.Part == QueuePart.Manual), .. after],
            CurrentIndex = history.Count,
            Shuffle = false
        };
    }

    /// <summary>
    /// Gets the next repeat mode in the Off, All, One cycle.
    /// </summary>
    public RepeatMode NextRepeat() => Repeat switch
    {
        RepeatMode.Off => RepeatMode.All,
        RepeatMode.All => RepeatMode.One,
        _ => RepeatMode.Off
    };

    internal IEnumerable<int> NextIndices(bool automatic, bool wrap = true)
    {
        if (Current is null || (automatic && StopAfterCurrent))
            yield break;

        if (automatic && Repeat == RepeatMode.One)
        {
            yield return CurrentIndex;
            yield break;
        }

        for (var i = CurrentIndex + 1; i < Entries.Length; i++)
            yield return i;

        if (wrap && Repeat == RepeatMode.All)
        {
            for (var i = 0; i <= CurrentIndex; i++)
                yield return i;
        }
    }

    internal PlaybackQueue RestoreEntries(ImmutableArray<QueueEntry> entries, long currentId, bool stopAfterCurrent)
    {
        var queue = this with { Entries = entries, StopAfterCurrent = stopAfterCurrent };
        var currentIndex = queue.IndexOf(currentId);
        if (currentIndex < 0)
            currentIndex = Math.Min(Math.Max(0, CurrentIndex), entries.Length - 1);
        return queue with { CurrentIndex = currentIndex, Entries = PartitionUpcoming(entries, currentIndex) };
    }

    private static ImmutableArray<QueueEntry> PartitionUpcoming(ImmutableArray<QueueEntry> entries, int current)
        => [.. entries.Take(current + 1), .. entries.Skip(current + 1).OrderBy(entry => entry.Part)];

    private static void Permute(Span<QueueEntry> entries, int seed)
    {
        var random = new Random(seed);
        for (var index = entries.Length - 1; index > 0; index--)
        {
            var other = random.Next(index + 1);
            (entries[index], entries[other]) = (entries[other], entries[index]);
        }
    }
}
