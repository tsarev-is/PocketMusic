namespace PocketMusic.Core.Playback;

/// <summary>
/// A track the app puts into the queue.
/// </summary>
/// <param name="TrackId">
/// The track.
/// </param>
/// <param name="Origin">
/// The surface that chose it and its row in the journal of shown recommendations.
/// </param>
public sealed record RefillTrack(long TrackId, QueueOrigin Origin);

/// <summary>
/// The next tracks of an endless queue: of a radio or of the section «Автопродолжение». It is made for one moment of the queue and is ignored
/// when the queue has moved on since.
/// </summary>
/// <param name="Part">
/// <see cref="QueuePart.Source"/> for a radio, <see cref="QueuePart.Autoplay"/> for the section.
/// </param>
/// <param name="Source">
/// The source of the queue it was made for.
/// </param>
/// <param name="CurrentEntryId">
/// The entry that was playing then.
/// </param>
/// <param name="Tracks">
/// The tracks.
/// </param>
/// <param name="Replace">
/// The tracks take the place of the upcoming ones of the same part; otherwise they follow them.
/// </param>
public sealed record QueueRefill(QueuePart Part, QueueSource? Source, long CurrentEntryId, IReadOnlyList<RefillTrack> Tracks, bool Replace)
{
    /// <summary>
    /// The <see cref="PlaybackQueue.Revision"/> the tracks were chosen for, or <see langword="null"/> when only the current track matters.
    /// </summary>
    public long? Revision { get; init; }

    /// <summary>
    /// The tracks wait for an early skip of the current one: they already know of it, so the track after the skip does too.
    /// </summary>
    public bool OnSkip { get; init; }

    /// <summary>
    /// Another source for the same queue: «Моё радио» goes on without its mood. It changes nothing else, so it does not depend on the track
    /// that plays; the tracks follow in the next refill.
    /// </summary>
    public QueueSource? NextSource { get; init; }
}
