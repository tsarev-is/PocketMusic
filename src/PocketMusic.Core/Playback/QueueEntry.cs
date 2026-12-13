namespace PocketMusic.Core.Playback;

/// <summary>
/// A distinct queue occurrence of a library track or of a track outside the collection.
/// </summary>
/// <param name="EntryId">
/// Unique occurrence ID within the queue.
/// </param>
/// <param name="TrackId">
/// Library track ID, or the negative number of a network track (<see cref="NetworkTracks.NetworkTrackIds"/>).
/// </param>
/// <param name="Part">
/// Manual upcoming block or context source sequence.
/// </param>
/// <param name="SourceIndex">
/// Zero-based index inside the original source list, or <c>-1</c> for manual entries.
/// </param>
/// <param name="Origin">
/// Surface and initiator metadata for the listening journal.
/// </param>
public sealed record QueueEntry(
    long EntryId,
    long TrackId,
    QueuePart Part,
    int SourceIndex = -1,
    QueueOrigin? Origin = null)
{
    /// <summary>
    /// Whether the track is outside the collection and plays by a stream.
    /// </summary>
    public bool IsNetwork => NetworkTracks.NetworkTrackIds.IsNetwork(TrackId);

    /// <summary>
    /// Returns <see cref="Origin"/> when populated, or the default origin for <see cref="Part"/>.
    /// </summary>
    public QueueOrigin EffectiveOrigin => Origin ?? (Part == QueuePart.Manual ? QueueOrigin.Manual : QueueOrigin.Default);
}
