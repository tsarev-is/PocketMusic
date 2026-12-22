using System.Collections.Immutable;

namespace PocketMusic.Core.Playback;

/// <summary>
/// The bounded slice of the queue installed in the native player.
/// </summary>
public sealed record PlaybackWindow(ImmutableArray<WindowItem> Items, int CurrentIndex)
{
    public static PlaybackWindow Empty { get; } = new([], -1);

    /// <summary>
    /// Gets whether entries further on were left for later: too many files before them have gone.
    /// </summary>
    internal bool HasMoreAhead { get; init; }

    // An entry is known when to resolve it asks nobody: past those the search goes on, so each new window reaches further.
    internal static PlaybackWindow Create(PlaybackQueue queue, Func<QueueEntry, PlaybackTrack?> resolve, Func<QueueEntry, bool>? passesOver = null,
        Func<QueueEntry, bool>? isKnown = null)
    {
        if (queue.Current is not { } current || resolve(current) is not { } currentTrack)
            return Empty;

        var gap = 0;
        var behind = new List<WindowItem>();
        for (var index = queue.CurrentIndex - 1; index >= 0 && behind.Count < PlaybackTuning.WindowBehind && gap < PlaybackTuning.WindowGap; index--)
        {
            if (Take(queue.Entries[index]) is { } item)
                behind.Add(item);
        }

        behind.Reverse();
        var items = behind.ToImmutableArray().ToBuilder();
        var currentIndex = items.Count;
        items.Add(new(current, currentTrack));
        gap = 0;
        var hasMore = false;
        // Manual transport needs the successor even with native repeat-one.
        foreach (var index in queue.NextIndices(automatic: false))
        {
            if (queue.StopAfterCurrent || queue.RepeatsSingleEntry || items.Count - currentIndex > PlaybackTuning.WindowAhead)
                break;

            if (gap >= PlaybackTuning.WindowGap)
            {
                hasMore = true;
                break;
            }

            if (Take(queue.Entries[index]) is { } item)
                items.Add(item);
        }

        return new(items.ToImmutable(), currentIndex) { HasMoreAhead = hasMore };

        WindowItem? Take(QueueEntry entry)
        {
            if (passesOver?.Invoke(entry) == true)
                return null;
            var known = isKnown?.Invoke(entry) == true;
            if (resolve(entry) is { } track)
                return new(entry, track);
            if (!known)
                gap++;
            return null;
        }
    }

    internal WindowEdit? PortEdits(PlaybackWindow old, int oldCurrent, string? replacedPath = null)
    {
        if (oldCurrent < 0 || oldCurrent >= old.Items.Length || CurrentIndex < 0 ||
            !Retain(old.Items[oldCurrent], Items[CurrentIndex]))
            return null;

        var left = 0;
        while (oldCurrent - left > 0 && CurrentIndex - left > 0 &&
            Retain(old.Items[oldCurrent - left - 1], Items[CurrentIndex - left - 1]))
            left++;

        var right = 0;
        while (oldCurrent + right + 1 < old.Items.Length && CurrentIndex + right + 1 < Items.Length &&
            Retain(old.Items[oldCurrent + right + 1], Items[CurrentIndex + right + 1]))
            right++;

        return new(oldCurrent - left, oldCurrent + right + 1,
            Items[..(CurrentIndex - left)], Items[(CurrentIndex + right + 1)..]);

        bool Retain(WindowItem previous, WindowItem next) =>
            (replacedPath is null || previous.Track.Path != replacedPath) && SameMedia(previous, next);
    }

    internal static bool SameMedia(WindowItem a, WindowItem b)
        => a.Entry.EntryId == b.Entry.EntryId && a.Track == b.Track;
}
