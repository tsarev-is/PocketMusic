using System.Collections.Immutable;

namespace PocketMusic.Core.Playback;

/// <summary>
/// The bounded slice of the queue installed in the native player.
/// </summary>
public sealed record PlaybackWindow(ImmutableArray<WindowItem> Items, int CurrentIndex)
{
    public static PlaybackWindow Empty { get; } = new([], -1);

    internal static PlaybackWindow Create(PlaybackQueue queue, Func<QueueEntry, PlaybackTrack?> resolve, Func<QueueEntry, bool>? passesOver = null)
    {
        if (queue.Current is not { } current || resolve(current) is not { } currentTrack)
            return Empty;

        var behind = new List<WindowItem>();
        for (var index = queue.CurrentIndex - 1; index >= 0 && behind.Count < PlaybackTuning.WindowBehind; index--)
        {
            var entry = queue.Entries[index];
            if (passesOver?.Invoke(entry) != true && resolve(entry) is { } track)
                behind.Add(new(entry, track));
        }

        behind.Reverse();
        var items = behind.ToImmutableArray().ToBuilder();
        var currentIndex = items.Count;
        items.Add(new(current, currentTrack));
        // Manual transport needs the successor even with native repeat-one.
        foreach (var index in queue.NextIndices(automatic: false))
        {
            if (queue.StopAfterCurrent || queue.RepeatsSingleEntry || items.Count - currentIndex > PlaybackTuning.WindowAhead)
                break;

            var entry = queue.Entries[index];
            if (passesOver?.Invoke(entry) != true && resolve(entry) is { } track)
                items.Add(new(entry, track));
        }

        return new(items.ToImmutable(), currentIndex);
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
