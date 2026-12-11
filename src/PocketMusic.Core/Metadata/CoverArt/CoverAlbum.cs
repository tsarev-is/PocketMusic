using Microsoft.Data.Sqlite;
using PocketMusic.Core.Library.Data;

namespace PocketMusic.Core.Metadata.CoverArt;

internal sealed record CoverTrack(long Id, string Path, string Title, int? Duration, bool Embedded);
internal sealed record CoverAlbum(long Id, string Artist, string Title, string? Mbid, string? Group,
    long? ArtworkId, string? Sha256, int Side, string? SourcePath, string? SourceKind,
    string? Provider, string? Reference, int? RequestedSize, string? OriginSha256, string? PerceptualHash,
    bool Managed, bool Small, string? FolderFile, string? FolderSha256, long? ReplacedArtworkId, string? CopyTarget, string? ReplacedFolderPath, string? ReplacedFolderHash)
{
    internal IReadOnlyList<CoverTrack> Tracks { get; private set; } = [];

    // A cached edition thumbnail can be displayed until the cover policy publishes a verified image.
    internal const string NeedsCover = "(r.artwork_id IS NULL OR (r.artwork_id IS r.edition_artwork_id AND o.artwork_id IS NOT r.artwork_id))";

    internal static CoverAlbum? Read(SqliteConnection connection, long releaseId)
    {
        var album = connection.Query(
            $"""
            SELECT r.id, ar.name, r.title, r.mbid, g.mbid, a.id, a.sha256, min(a.width,a.height),
                   a.source_path, a.source_kind, o.provider, o.ref, o.requested_size, o.sha256, o.phash,
                   CASE WHEN o.artwork_id = r.artwork_id THEN o.app_managed ELSE 0 END,
                   o.small, o.folder_file, o.folder_sha256, o.replaced_artwork_id, o.copy_target,
                   CASE WHEN replaced.source_kind='folder' THEN replaced.source_path END, replaced.sha256
            FROM release r JOIN artist ar ON ar.id = r.album_artist_id
            LEFT JOIN release_group g ON g.id = r.release_group_id
            LEFT JOIN cover_origin o ON o.release_id = r.id
            LEFT JOIN artwork a ON a.id = r.artwork_id AND NOT {NeedsCover}
            LEFT JOIN artwork replaced ON replaced.id = o.replaced_artwork_id
            WHERE r.id = @id
            """,
            r => new CoverAlbum(r.GetInt64(0), r.GetString(1), r.GetString(2), r.GetStringOrNull(3), r.GetStringOrNull(4),
                r.GetInt64OrNull(5), r.GetStringOrNull(6), r.GetInt32OrNull(7) ?? 0, r.GetStringOrNull(8), r.GetStringOrNull(9),
                r.GetStringOrNull(10), r.GetStringOrNull(11), r.GetInt32OrNull(12), r.GetStringOrNull(13), r.GetStringOrNull(14),
                !r.IsDBNull(15) && r.GetBoolean(15), !r.IsDBNull(16) && r.GetBoolean(16), r.GetStringOrNull(17),
                r.GetStringOrNull(18), r.GetInt64OrNull(19), r.GetStringOrNull(20), r.GetStringOrNull(21), r.GetStringOrNull(22)), ("@id", releaseId)).SingleOrDefault();
        if (album is not null)
        {
            album.Tracks = connection.Query(
                """
                SELECT t.id, f.path, coalesce(t.title_override, rec.title), coalesce(f.duration_ms, rec.duration_ms), f.artwork_id IS NOT NULL
                FROM track t JOIN recording rec ON rec.id = t.recording_id
                JOIN track_file tf ON tf.track_id = t.id
                JOIN file f ON f.id = tf.file_id AND f.publish_state = 'published'
                WHERE t.release_id = @id AND t.state = 'active'
                ORDER BY coalesce(t.disc_no, 1), t.track_no IS NULL, t.track_no, t.id, tf.is_primary DESC, f.path
                """, r => new CoverTrack(r.GetInt64(0), r.GetString(1), r.GetString(2), r.GetInt32OrNull(3), r.GetBoolean(4)), ("@id", releaseId));
        }

        return album;
    }
}
