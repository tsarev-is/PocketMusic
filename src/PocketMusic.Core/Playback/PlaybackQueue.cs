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
    /// Whether the app goes on with similar tracks after the end of the queue («Автопродолжение»).
    /// </summary>
    public bool Autoplay { get; init; }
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
    /// <summary>
    /// Whether «следующий» has somewhere to go: an entry after the current one, the start of a repeated queue, or a radio that brings more.
    /// </summary>
    public bool CanSkipNext => CanSkipPast(ImmutableHashSet<long>.Empty);

    internal bool CanSkipPast(IReadOnlySet<long> passedOver) => Current is null || NextIndices(automatic: false).Any(index => !passedOver.Contains(Entries[index].EntryId)) ||
        Recommendations.Endless.RadioSeed.Of(Source) is not null;

    /// <summary>
    /// Whether the app chose this entry itself: for a radio, for «Автопродолжение», or for one of its lists. A drag to another part of the
    /// queue does not change it, so the origin of the entry decides and not its part.
    /// </summary>
    internal bool IsOffer(QueueEntry entry)
    {
        var origin = entry.EffectiveOrigin;
        // A list of the app keeps its edition wherever it was started: also as a playlist of the library. «Умное перемешивание» gives its list
        // to the whole album, and the tracks that were there before it have no row in the list.
        return origin.ListId is not null && origin.ListRow is not -1 || Recommendations.RecommendationSurfaces.IsAutomatic(origin.SurfaceType) || Recommendations.Editions.EditionCatalog.ParseIssueId(origin.SurfaceId) is not null ||
            // A list that came from a paired device and is not here has no ID, neither in the queue nor in its entries.
            Source is not null && origin.SurfaceId == Source.Id && (origin.SurfaceId is not null || entry.Part == QueuePart.Source) &&
            Recommendations.RecommendationSurfaces.IsAutomatic(Source.Type);
    }

    /// <summary>
    /// The entries the queue does not come to by itself: what the app chose and the owner answered with «Меньше такого». Only a press on
    /// its row plays such a track, once; an album, a playlist of the owner and what was added by hand play as they are.
    /// </summary>
    /// <param name="disliked">
    /// Reads the disliked tracks; asked only when the app chose something in the queue.
    /// </param>
    /// <returns>
    /// The IDs of the entries.
    /// </returns>
    internal ImmutableHashSet<long> PassedOver(Func<IReadOnlySet<long>> disliked)
    {
        var offers = Entries.Where(IsOffer).ToArray();
        if (offers.Length == 0)
            return [];
        var tracks = disliked();
        return [.. offers.Where(entry => tracks.Contains(entry.TrackId)).Select(entry => entry.EntryId)];
    }

    internal bool RepeatsSingleEntry => Repeat == RepeatMode.All && Entries.Length == 1;
    /// <summary>
    /// Indicates that the queue has a current entry to include in a playlist.
    /// </summary>
    public bool CanSave => Current is not null;
    /// <summary>
    /// Checks whether this index can move toward the current entry.
    /// </summary>
    public bool CanMoveUp(int index) => index < Entries.Length && (index > CurrentIndex + 1 || index > CurrentIndex && Entries[index].Part == QueuePart.Autoplay);
    /// <summary>
    /// Checks whether this index can move away from the current entry.
    /// </summary>
    public bool CanMoveDown(int index) => index > CurrentIndex && index < Entries.Length - 1 &&
        (Entries[index].Part == QueuePart.Autoplay || Entries[index + 1].Part != QueuePart.Autoplay);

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
        var inserts = context.Inserts?.ToHashSet();
        var sourceIndices = context.SourceIndices;
        var lastId = LastEntryId;
        var entries = context.TrackIds
            .Select((track, index) => (
                track,
                sourceIndex: sourceIndices is not null && index < sourceIndices.Count ? sourceIndices[index] : index,
                origin: autoOrigin with
                {
                    SurfaceType = inserts?.Contains(index) == true ? Recommendations.RecommendationSurfaces.SmartShuffle : surfaceType,
                    ExposureId = context.ExposureIds is { } exposures && index < exposures.Count && exposures[index] != 0 ? exposures[index] : null,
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
            userSelectedEntryId = context.Order == QueueOrder.App ? null : entries[current].EntryId;
            if (Shuffle && context.Order == QueueOrder.Owner)
                Permute(entries.AsSpan(current + 1), seed);
        }

        return this with
        {
            Entries = [.. entries.Take(current + 1), .. manual, .. entries.Skip(current + 1)],
            CurrentIndex = current,
            LastEntryId = lastId,
            Source = context.Source,
            Shuffle = context.Order == QueueOrder.Owner && (Shuffle || context.Shuffle),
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
    /// Removes every occurrence of the supplied tracks: from the history, from the upcoming entries and the current one.
    /// </summary>
    /// <param name="tracks">
    /// The track IDs.
    /// </param>
    /// <param name="keep">
    /// The entry that stays even when its track is one of them.
    /// </param>
    /// <returns>
    /// The queue. When its current entry is removed, the next one takes its place, or the first one of a queue that repeats; at the end of the
    /// queue the last one left before it.
    /// </returns>
    public PlaybackQueue Remove(IReadOnlySet<long> tracks, long? keep = null)
    {
        bool Stays(QueueEntry entry) => entry.EntryId == keep || !tracks.Contains(entry.TrackId);
        if (Entries.All(Stays))
            return this;

        var entries = Entries.Where(Stays).ToImmutableArray();
        var index = History.Count(Stays);
        if (CurrentIndex < 0 || Stays(Entries[CurrentIndex]))
            return this with { Entries = entries, CurrentIndex = CurrentIndex < 0 ? CurrentIndex : index };

        return this with
        {
            Entries = entries,
            CurrentIndex = index < entries.Length ? index : EndsWithout(tracks) ? entries.Length - 1 : 0,
            Source = entries.IsEmpty ? null : Source,
            StopAfterCurrent = false,
            UserSelectedEntryId = null,
        };
    }

    /// <summary>
    /// Whether nothing is left to play after the current entry once these tracks are removed.
    /// </summary>
    internal bool EndsWithout(IReadOnlySet<long> tracks) =>
        !Upcoming.Any(entry => !tracks.Contains(entry.TrackId)) &&
        (StopAfterCurrent || Repeat != RepeatMode.All || Entries.All(entry => tracks.Contains(entry.TrackId)));

    /// <summary>
    /// Moves an upcoming entry and adopts the destination part.
    /// </summary>
    public PlaybackQueue Move(int from, int to)
    {
        if (from <= CurrentIndex || to <= CurrentIndex || from >= Entries.Length || to >= Entries.Length || from == to)
            return this;

        var entry = Entries[from];
        if (entry.Part != QueuePart.Autoplay && Entries[to].Part == QueuePart.Autoplay)
        {
            // What the owner put into the queue does not become a guess of the app: it stops before the section.
            while (Entries[to].Part == QueuePart.Autoplay)
                to--;
            if (to == from)
                return this;
        }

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
    /// Makes a track of «Автопродолжение» an ordinary entry at the end of «Далее»: the app no longer replaces it.
    /// </summary>
    public PlaybackQueue Pin(int index)
    {
        if (index <= CurrentIndex || index >= Entries.Length || Entries[index].Part != QueuePart.Autoplay)
            return this;

        var first = index;
        while (first - 1 > CurrentIndex && Entries[first - 1].Part == QueuePart.Autoplay)
            first--;
        var afterSource = first - 1 > CurrentIndex && Entries[first - 1].Part == QueuePart.Source;
        var pinned = Entries[index] with
        {
            Part = afterSource ? QueuePart.Source : QueuePart.Manual,
            SourceIndex = afterSource ? Entries.Max(entry => entry.SourceIndex) + 1 : -1,
        };
        return this with { Entries = Entries.RemoveAt(index).Insert(first, pinned) };
    }

    /// <summary>
    /// A number that changes with everything the next tracks depend on: what plays, what stands after it and how the queue goes on.
    /// </summary>
    public long Revision
    {
        get
        {
            // FNV-1a: the same in every process and on both sides of the session.
            var hash = unchecked((long)14695981039346656037);
            void Add(long value) => hash = unchecked((hash ^ value) * 1099511628211);
            Add((long)Repeat);
            Add(Autoplay ? 1 : 0);
            Add(StopAfterCurrent ? 1 : 0);
            foreach (var entry in Entries.Skip(Math.Max(0, CurrentIndex)))
            {
                Add(entry.EntryId);
                Add((long)entry.Part);
            }

            return hash;
        }
    }

    /// <summary>
    /// Gets how many upcoming entries stand before the section «Автопродолжение».
    /// </summary>
    internal int OwnUpcoming => Upcoming.TakeWhile(entry => entry.Part != QueuePart.Autoplay).Count();

    /// <summary>
    /// Puts the next tracks the app chose into the queue. What was added by hand keeps its place; a refill made for another moment of the
    /// queue changes nothing.
    /// </summary>
    public PlaybackQueue Refill(QueueRefill refill, IReadOnlySet<long> excluded)
    {
        if (refill.NextSource is { } next)
            return Source?.Type == refill.Source?.Type && Source?.Id == refill.Source?.Id ? this with { Source = next } : this;

        if (Current is not { } current || current.EntryId != refill.CurrentEntryId || StopAfterCurrent || Source?.Type != refill.Source?.Type ||
            Source?.Id != refill.Source?.Id || refill.Part == QueuePart.Autoplay && (!Autoplay || Repeat != RepeatMode.Off) ||
            refill.Revision is { } revision && revision != Revision)
            return this;

        var lastId = LastEntryId;
        var lastIndex = Entries.Select(entry => entry.SourceIndex).DefaultIfEmpty(-1).Max();
        var added = refill.Tracks.Where(track => !excluded.Contains(track.TrackId))
            .Select(track => new QueueEntry(++lastId, track.TrackId, refill.Part, refill.Part == QueuePart.Source ? ++lastIndex : -1, track.Origin)).ToArray();
        var upcoming = Upcoming.Where(entry => !refill.Replace || entry.Part != refill.Part).Concat(added).OrderBy(entry => entry.Part);

        // A radio goes on for hours: only the last hundreds of tracks stay in «Было».
        var dropped = Math.Max(0, CurrentIndex - MaxEndlessHistory);
        return this with
        {
            Entries = [.. Entries.Skip(dropped).Take(CurrentIndex + 1 - dropped), .. upcoming],
            CurrentIndex = CurrentIndex - dropped,
            LastEntryId = lastId,
        };
    }

    /// <summary>
    /// Switches «Автопродолжение»; without it the tracks of the section leave the queue.
    /// </summary>
    public PlaybackQueue SetAutoplay(bool enabled) => enabled == Autoplay ? this : WithoutAutoplay() with { Autoplay = enabled };

    internal PlaybackQueue WithoutAutoplay() => !Upcoming.Any(entry => entry.Part == QueuePart.Autoplay) ? this
        : this with { Entries = [.. Entries.Take(CurrentIndex + 1), .. Upcoming.Where(entry => entry.Part != QueuePart.Autoplay)] };

    private const int MaxEndlessHistory = 300;

    /// <summary>
    /// Clears «Далее» while keeping the current track, the history and the section «Автопродолжение».
    /// </summary>
    public PlaybackQueue Clear()
    {
        if (Current is null)
            return this;

        var rest = Upcoming.Skip(OwnUpcoming).ToArray();
        return this with
        {
            Entries = [.. Entries.Take(CurrentIndex + 1), .. rest],
            StopAfterCurrent = rest.Length == 0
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
            (rawCurrent.Part != QueuePart.Source && entry.SourceIndex == sourceIndex)).ToArray();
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
            Entries = [.. history, rawCurrent, .. Upcoming.Where(entry => entry.Part == QueuePart.Manual), .. after,
                .. Upcoming.Where(entry => entry.Part == QueuePart.Autoplay)],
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
