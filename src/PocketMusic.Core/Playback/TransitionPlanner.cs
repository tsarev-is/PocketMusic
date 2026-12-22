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
    /// Counts the files of the next track that were replaced: a track prepared from a previous file is prepared again.
    /// </summary>
    public int NextRevision { get; init; }

    /// <summary>
    /// Absolute start of the overlap, or null to count back from the measured file end.
    /// </summary>
    public long? StartMs { get; init; }

    /// <summary>
    /// Last sound of the outgoing track, for a seek past the planned start.
    /// </summary>
    public long? AudibleEndMs { get; init; }

    /// <summary>
    /// Position to prepare on the incoming player.
    /// </summary>
    public long IncomingStartMs { get; init; }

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
    /// How much of the next track is on the phone when it plays by a stream, or <see langword="null"/> for a file.
    /// </summary>
    public long? NextBufferedMs { get; init; }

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
    /// A stream fades in only when so much of it is here beyond the overlap; otherwise it starts after the current track has ended.
    /// </summary>
    public const long StreamReserveMs = 10_000;

    /// <summary>
    /// Plans the transition of a pair.
    /// </summary>
    /// <param name="pair">
    /// The current and the next item with the state of the queue.
    /// </param>
    /// <param name="crossfadeSeconds">
    /// The setting «Кроссфейд»: 0 when it is off, otherwise from 1 to 12.
    /// </param>
    /// <param name="smooth">
    /// Whether to use the measured boundaries and compatibility of the pair.
    /// </param>
    /// <returns>
    /// The plan for the pair.
    /// </returns>
    public static TransitionPlan Plan(TransitionPair pair, int crossfadeSeconds, bool smooth = false)
    {
        var from = pair.Current.Entry.EntryId;
        var to = pair.Next?.Entry.EntryId;
        if (pair.Next is null || pair.StopAtEnd)
            return new(TransitionStyle.End, 0, from, null);

        if ((!smooth && crossfadeSeconds <= 0) || pair.Preview || pair.RepeatOne || pair.NextUnavailable ||
            !pair.Shuffled && !pair.MovedByHand && FollowsInRelease(pair.Current, pair.Next))
            return new(TransitionStyle.Gapless, 0, from, to);

        var current = pair.Current.Track;
        var next = pair.Next.Track;
        var seconds = crossfadeSeconds > 0 ? Math.Min(crossfadeSeconds, MaximumSeconds) : 4;
        var analyzed = smooth && CanMix(current) && CanMix(next);
        if (analyzed)
        {
            seconds = (TempoMatches(current.Bpm, next.Bpm), KeyMatches(current.Transition!, next.Transition!)) switch
            {
                (true, true) => 12,
                (false, false) => 3,
                _ => 6,
            };
        }
        var duration = seconds * 1_000L;
        var shorter = Shorter(pair.CurrentDurationMs ?? pair.Current.Track.DurationMs, pair.Next.Track.DurationMs);
        if (shorter is { } length)
            duration = Math.Min(duration, length / 3);
        if (duration < MinimumMs || pair.NextBufferedMs is { } buffered && buffered < duration + StreamReserveMs)
            return new(TransitionStyle.Gapless, 0, from, to);

        var plan = new TransitionPlan(TransitionStyle.Crossfade, duration, from, to);
        if (!analyzed) return plan;
        var outgoing = current.Transition!;
        var end = Math.Min(outgoing.AudibleEndMs, pair.CurrentDurationMs ?? outgoing.AudibleEndMs);
        return plan with
        {
            StartMs = Math.Max(0, Math.Min(outgoing.OutroStartMs, end - duration)),
            AudibleEndMs = end,
            IncomingStartMs = next.Transition!.AudibleStartMs,
        };
    }

    private static bool CanMix(PlaybackTrack track) =>
        track.Transition is { } facts && facts.AudibleEndMs > facts.AudibleStartMs;

    private static bool? TempoMatches(double? current, double? next)
    {
        if (current is not > 0 || next is not > 0) return null;
        bool Close(double bpm) => bpm >= current.Value * 0.94 && bpm <= current.Value * 1.06;
        return Close(next.Value) || Close(next.Value / 2) || Close(next.Value * 2);
    }

    private static bool? KeyMatches(Analysis.TransitionAnalysis a, Analysis.TransitionAnalysis b)
    {
        if (!a.HasKey || !b.HasKey) return null;
        if (a.Minor == b.Minor) return Math.Abs(a.Key - b.Key) is 0 or 5 or 7;
        var minor = a.Minor ? a : b;
        var major = a.Minor ? b : a;
        return (minor.Key + 3) % 12 == major.Key;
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
