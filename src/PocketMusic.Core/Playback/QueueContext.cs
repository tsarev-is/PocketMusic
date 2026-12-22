namespace PocketMusic.Core.Playback;

/// <summary>
/// The ordered source tracks and selected starting index for a play command.
/// </summary>
/// <param name="Source">
/// Identifies the source object being played.
/// </param>
/// <param name="TrackIds">
/// Ordered track IDs of the source.
/// </param>
/// <param name="StartIndex">
/// Index in <paramref name="TrackIds"/> to start playing from.
/// </param>
/// <param name="Shuffle">
/// When <see langword="true"/>, launches a shuffled pass across the entire context.
/// </param>
/// <param name="StartPositionMs">
/// Initial playback position within the starting track in milliseconds (used by «Продолжить»).
/// </param>
/// <param name="OriginSurface">
/// Optional surface override for journal events (for example <see cref="PlaybackSurfaces.Continue"/> while keeping <paramref name="Source"/> as the album or playlist).
/// </param>
/// <param name="SourceIndices">
/// Optional original zero-based indices within the underlying source object corresponding to each element of <paramref name="TrackIds"/>
/// when unavailable tracks were filtered out before starting playback.
/// </param>
/// <param name="ExposureIds">
/// The shown recommendations that correspond to each element of <paramref name="TrackIds"/> when the app chose the tracks
/// (see <see cref="QueueOrigin.ExposureId"/>); 0 for a track without one.
/// </param>
/// <param name="ListId">
/// The edition of the generated list the queue is started from (<c>exposure.list_id</c>), or <see langword="null"/>.
/// </param>
/// <param name="ListRows">
/// The rows of that edition that correspond to each element of <paramref name="TrackIds"/>.
/// </param>
/// <param name="Order">
/// Who chose the tracks and their order: a radio and the smart shuffle keep theirs whatever the shuffle button says.
/// </param>
/// <param name="Inserts">
/// The elements of <paramref name="TrackIds"/> the smart shuffle put between the tracks of the list: they carry its surface, and only they
/// have an exposure.
/// </param>
public sealed record QueueContext(
    QueueSource Source,
    IReadOnlyList<long> TrackIds,
    int StartIndex = 0,
    bool Shuffle = false,
    long StartPositionMs = 0,
    string? OriginSurface = null,
    IReadOnlyList<int>? SourceIndices = null,
    IReadOnlyList<long>? ExposureIds = null,
    string? ListId = null,
    IReadOnlyList<int>? ListRows = null,
    QueueOrder Order = QueueOrder.Owner,
    IReadOnlyList<int>? Inserts = null)
{
    /// <summary>
    /// The list was started as a whole, or goes on where it was left: a track the owner disliked is passed over at its start too. Otherwise
    /// the first track is the one the owner pressed, and it plays whatever was said about it.
    /// </summary>
    public bool AsWhole { get; init; }

    /// <summary>
    /// The number <see cref="PlaybackChoices.Take" /> gave at the press, when the list had to be read first; <see langword="null" /> takes
    /// one when the queue is sent.
    /// </summary>
    public long? Choice { get; init; }
}

/// <summary>
/// Who chose the first track and the order of a queue.
/// </summary>
public enum QueueOrder
{
    /// <summary>
    /// The owner touched the first track; the shuffle button applies to the rest.
    /// </summary>
    Owner,

    /// <summary>
    /// The owner chose the first track, the app what follows («Радио по треку»).
    /// </summary>
    Seeded,

    /// <summary>
    /// The app chose the first track too.
    /// </summary>
    App,

    /// <summary>
    /// The owner asked for the list as it stands (a touch or a voice query in the car): the shuffle of the queue before does not apply to it.
    /// </summary>
    AsListed,
}
