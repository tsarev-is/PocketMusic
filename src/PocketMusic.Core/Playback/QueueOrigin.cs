namespace PocketMusic.Core.Playback;

/// <summary>
/// Records where a queue entry came from and whether the owner selected that specific track.
/// Persisted in <c>queue_entry</c> so that resumption after a long pause or process death inherits it.
/// </summary>
/// <param name="SurfaceType">
/// Surface type (see <see cref="PlaybackSurfaces"/>).
/// </param>
/// <param name="SurfaceId">
/// Optional identifier of the source object (such as release ID or playlist ID).
/// </param>
/// <param name="InitiatedBy">
/// Whether the owner explicitly picked this track.
/// </param>
/// <param name="ExposureId">
/// The shown recommendation (<c>exposure.id</c>) that put the track into the queue, or <see langword="null"/> for a track the owner chose.
/// </param>
/// <param name="ListId">
/// The edition of the generated list the track was started from (<c>exposure.list_id</c>), or <see langword="null"/>.
/// </param>
/// <param name="ListRow">
/// The row of that edition (<c>exposure.position</c>).
/// </param>
public sealed record QueueOrigin(
    string SurfaceType,
    string? SurfaceId = null,
    PlaybackInitiator InitiatedBy = PlaybackInitiator.Auto,
    long? ExposureId = null,
    string? ListId = null,
    int? ListRow = null)
{
    /// <summary>
    /// Default origin for source entries without an explicit context.
    /// </summary>
    public static QueueOrigin Default { get; } = new(PlaybackSurfaces.Tracks, null, PlaybackInitiator.Auto);

    /// <summary>
    /// Origin assigned to manually enqueued tracks («Играть следующим», «В конец очереди»).
    /// </summary>
    public static QueueOrigin Manual { get; } = new(PlaybackSurfaces.QueueManual, null, PlaybackInitiator.User);
}
