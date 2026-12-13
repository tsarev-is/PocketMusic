namespace PocketMusic.Core.Search;

/// <summary>
/// SQL fragments that tell whether an artist or an album has visible tracks. They name their indexes, because without table
/// statistics SQLite scans all active tracks for every candidate.
/// </summary>
internal static class SearchVisibility
{
    /// <summary>
    /// Condition: the artist has at least one visible track.
    /// </summary>
    /// <param name="artist">
    /// SQL expression of the artist ID.
    /// </param>
    /// <returns>
    /// A SQL condition.
    /// </returns>
    public static string ArtistHasTracks(string artist) => $"""
        EXISTS (SELECT 1 FROM recording_artist ra INDEXED BY ix_recording_artist_artist
            JOIN track v INDEXED BY ix_track_recording ON v.recording_id = ra.recording_id
            LEFT JOIN release vr ON vr.id = v.release_id
            WHERE ra.artist_id = {artist} AND v.state = 'active' AND v.hidden_at IS NULL AND vr.hidden_at IS NULL)
        """;

    /// <summary>
    /// Condition: the album has at least one visible track.
    /// </summary>
    /// <param name="release">
    /// SQL expression of the release ID.
    /// </param>
    /// <returns>
    /// A SQL condition.
    /// </returns>
    public static string AlbumHasTracks(string release) => $"""
        EXISTS (SELECT 1 FROM track v INDEXED BY ix_track_position
            WHERE v.release_id = {release} AND v.state = 'active' AND v.hidden_at IS NULL)
        """;

    /// <summary>
    /// Expression: number of visible tracks of an artist.
    /// </summary>
    /// <param name="artist">
    /// SQL expression of the artist ID.
    /// </param>
    /// <returns>
    /// A scalar subquery.
    /// </returns>
    public static string ArtistTrackCount(string artist) => $"""
        (SELECT count(DISTINCT v.id) FROM recording_artist ra INDEXED BY ix_recording_artist_artist
            JOIN track v INDEXED BY ix_track_recording ON v.recording_id = ra.recording_id
            LEFT JOIN release vr ON vr.id = v.release_id
            WHERE ra.artist_id = {artist} AND v.state = 'active' AND v.hidden_at IS NULL AND vr.hidden_at IS NULL)
        """;

    /// <summary>
    /// Expression: number of albums with visible tracks of an artist.
    /// </summary>
    /// <param name="artist">
    /// SQL expression of the artist ID.
    /// </param>
    /// <returns>
    /// A scalar subquery.
    /// </returns>
    public static string ArtistAlbumCount(string artist) => $"""
        (SELECT count(DISTINCT v.release_id) FROM recording_artist ra INDEXED BY ix_recording_artist_artist
            JOIN track v INDEXED BY ix_track_recording ON v.recording_id = ra.recording_id
            LEFT JOIN release vr ON vr.id = v.release_id
            WHERE ra.artist_id = {artist} AND v.state = 'active' AND v.hidden_at IS NULL AND vr.hidden_at IS NULL)
        """;

    /// <summary>
    /// Expression: number of visible tracks of an album.
    /// </summary>
    /// <param name="release">
    /// SQL expression of the release ID.
    /// </param>
    /// <returns>
    /// A scalar subquery.
    /// </returns>
    public static string AlbumTrackCount(string release) => $"""
        (SELECT count(*) FROM track v INDEXED BY ix_track_position
            WHERE v.release_id = {release} AND v.state = 'active' AND v.hidden_at IS NULL)
        """;
}
