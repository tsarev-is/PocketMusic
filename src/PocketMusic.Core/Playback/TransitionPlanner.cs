namespace PocketMusic.Core.Playback;

/// <summary>
/// How the current track hands over to the next one.
/// </summary>
public enum TransitionStyle
{
    /// <summary>
    /// The next track starts right after the current one, without a pause and without an overlap.
    /// </summary>
    Gapless,

    /// <summary>
    /// The current track fades out while the next one fades in.
    /// </summary>
    Crossfade,

    /// <summary>
    /// Nothing follows: the queue ends, the sleep timer stops at the end of the track or the queue stops after it.
    /// </summary>
    End,
}

/// <summary>
/// The transition planned for a pair of window items.
/// </summary>
/// <param name="Style">
/// How the tracks hand over.
/// </param>
/// <param name="DurationMs">
/// The length of the overlap for <see cref="TransitionStyle.Crossfade"/>, otherwise 0.
/// </param>
/// <param name="FromEntryId">
/// The queue entry that plays now, or <see langword="null"/> when nothing plays.
/// </param>
/// <param name="ToEntryId">
/// The queue entry that follows it, or <see langword="null"/> when nothing follows.
/// </param>
public sealed record TransitionPlan(TransitionStyle Style, long DurationMs = 0, long? FromEntryId = null, long? ToEntryId = null)
{
    /// <summary>
    /// The plan while nothing plays.
    /// </summary>
    public static TransitionPlan None { get; } = new(TransitionStyle.Gapless);
}

/// <summary>
/// The facts about the current and the next window item that decide their transition.
/// </summary>
/// <param name="Current">
/// The item that plays.
/// </param>
/// <param name="Next">
/// The item the player goes on with, or <see langword="null"/> at the end of the queue.
/// </param>
public sealed record TransitionPair(WindowItem Current, WindowItem? Next)
{
    /// <summary>
    /// Whether the queue is shuffled.
    /// </summary>
    public bool Shuffled { get; init; }

    /// <summary>
    /// Whether the current track repeats («Повтор одного», or a queue of one entry repeated).
    /// </summary>
    public bool RepeatOne { get; init; }

    /// <summary>
    /// Whether a preview plays in place of the queue.
    /// </summary>
    public bool Preview { get; init; }

    /// <summary>
    /// Whether playback stops at the end of the current track (the sleep timer «до конца трека», a cleared queue).
    /// </summary>
    public bool StopAtEnd { get; init; }

    /// <summary>
    /// Whether the next track could not be prepared.
    /// </summary>
    public bool NextUnavailable { get; init; }

    /// <summary>
    /// Whether the owner moved one of the two by hand: a moved track never continues an album gapless.
    /// </summary>
    public bool MovedByHand { get; init; }

    /// <summary>
    /// The measured length of the current track, when the player knows it better than the catalogue.
    /// </summary>
    public long? CurrentDurationMs { get; init; }
}

/// <summary>
/// Decides between a gapless transition, a crossfade and the end of playback for each pair of tracks.
/// </summary>
public static class TransitionPlanner
{
    /// <summary>
    /// The shortest overlap worth a crossfade; a shorter one plays gapless.
    /// </summary>
    public const long MinimumMs = 1_000;

    /// <summary>
    /// The longest crossfade the setting offers, in seconds.
    /// </summary>
    public const int MaximumSeconds = 12;

    /// <summary>
    /// Plans the transition of a pair.
    /// </summary>
    /// <param name="pair">
    /// The current and the next item with the state of the queue.
    /// </param>
    /// <param name="crossfadeSeconds">
    /// The setting «Кроссфейд»: 0 when it is off, otherwise from 1 to 12.
    /// </param>
    /// <returns>
    /// The plan for the pair.
    /// </returns>
    public static TransitionPlan Plan(TransitionPair pair, int crossfadeSeconds)
    {
        var from = pair.Current.Entry.EntryId;
        var to = pair.Next?.Entry.EntryId;
        if (pair.Next is null || pair.StopAtEnd)
            return new(TransitionStyle.End, 0, from, null);

        if (crossfadeSeconds <= 0 || pair.Preview || pair.RepeatOne || pair.NextUnavailable ||
            !pair.Shuffled && !pair.MovedByHand && FollowsInRelease(pair.Current, pair.Next))
            return new(TransitionStyle.Gapless, 0, from, to);

        var duration = Math.Min(crossfadeSeconds, MaximumSeconds) * 1_000L;
        var shorter = Shorter(pair.CurrentDurationMs ?? pair.Current.Track.DurationMs, pair.Next.Track.DurationMs);
        if (shorter is { } length)
            duration = Math.Min(duration, length / 3);
        return duration < MinimumMs
            ? new(TransitionStyle.Gapless, 0, from, to)
            : new(TransitionStyle.Crossfade, duration, from, to);
    }

    /// <summary>
    /// Whether the next item continues the release in its order: the same release, the next number (on the next disc, the first one)
    /// and the next place in the source the queue was started from. An entry the owner put or moved there by hand does not count.
    /// </summary>
    /// <param name="current">
    /// The item that plays.
    /// </param>
    /// <param name="next">
    /// The item after it.
    /// </param>
    /// <returns>
    /// <see langword="true"/> when the two should play gapless.
    /// </returns>
    public static bool FollowsInRelease(WindowItem current, WindowItem next)
    {
        if (current.Track.ReleaseId is not { } release || next.Track.ReleaseId != release ||
            current.Entry.Part != QueuePart.Source || next.Entry.Part != QueuePart.Source ||
            current.Entry.SourceIndex < 0 || next.Entry.SourceIndex != current.Entry.SourceIndex + 1)
            return false;

        if (current.Track.TrackNumber is not { } number || next.Track.TrackNumber is not { } following)
            return true;

        var disc = current.Track.DiscNumber ?? 1;
        var nextDisc = next.Track.DiscNumber ?? 1;
        return nextDisc == disc && following == number + 1 || nextDisc == disc + 1 && following == 1;
    }

    private static long? Shorter(long? a, long? b) => a is > 0 && b is > 0 ? Math.Min(a.Value, b.Value) : a is > 0 ? a : b is > 0 ? b : null;
}
