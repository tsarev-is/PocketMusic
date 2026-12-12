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
/// (see <see cref="QueueOrigin.ExposureId"/>).
/// </param>
/// <param name="ListId">
/// The edition of the generated list the queue is started from (<c>exposure.list_id</c>), or <see langword="null"/>.
/// </param>
/// <param name="ListRows">
/// The rows of that edition that correspond to each element of <paramref name="TrackIds"/>.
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
    IReadOnlyList<int>? ListRows = null);
