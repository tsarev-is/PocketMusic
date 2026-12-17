using PocketMusic.Core.Library.Data;

namespace PocketMusic.Core.Library;

/// <summary>
/// A primary published file eligible for the sharing catalogue.
/// </summary>
public sealed record ShareableFile(long Id, string Path, long Size);

/// <summary>
/// Reads the current sharing catalogue from committed primary library files.
/// </summary>
public sealed class SharingIndex(LibraryDatabase database)
{
    /// <summary>
    /// Lists shareable files for the Soulseek index.
    /// </summary>
    public Task<IReadOnlyList<ShareableFile>> ReadAsync(CancellationToken token = default) =>
        ReadAsync(includeHidden: false, token);

    // Of two copies of one track in a gathered album peers see the better one, as long as it is there.
    private const string NotLesser =
        """
        NOT EXISTS (SELECT 1 FROM album_change_member m JOIN album_change g ON g.id=m.change_id
            JOIN file better ON better.id=m.lesser_of JOIN track_file btf ON btf.file_id=better.id AND btf.is_primary=1
            JOIN track bt ON bt.id=btf.track_id
            WHERE m.file_id=f.id AND g.kind='regroup' AND g.undo_of IS NULL AND g.state IN ('switched','done') AND coalesce(g.decision,'')<>'undone'
              AND better.publish_state='published' AND bt.state='active')
        """;

    /// <summary>
    /// Lists primary published files, optionally including tracks hidden from the owner.
    /// </summary>
    // A file that is on its way to its new place or bytes is not shown: a start after a kill reads the list before the change is settled.
    private const string NotChanging =
        """
        NOT EXISTS (SELECT 1 FROM album_change_member m JOIN album_change g ON g.id=m.change_id WHERE m.file_id=f.id AND g.state IN ('installing','switched'))
        AND NOT EXISTS (SELECT 1 FROM enrichment_item e WHERE e.file_id=f.id AND e.write_state='swapped')
        """;

    internal Task<IReadOnlyList<ShareableFile>> ReadAsync(bool includeHidden, CancellationToken token) =>
        database.ReadAsync<IReadOnlyList<ShareableFile>>(c => c.Query(includeHidden
            ? $"""
              SELECT DISTINCT f.id, f.path, f.size FROM track_file tf
              JOIN file f ON f.id=tf.file_id JOIN track t ON t.id=tf.track_id
              WHERE tf.is_primary=1 AND f.publish_state='published' AND t.state='active' AND {NotLesser} AND {NotChanging}
              ORDER BY f.path
              """
            : $"SELECT f.id, f.path, f.size FROM v_shareable_file f WHERE {NotLesser} AND {NotChanging} ORDER BY f.path",
            r => new ShareableFile(r.GetInt64(0), r.GetString(1), r.GetInt64(2))), token);

    /// <summary>
    /// Finds the shared file of one track.
    /// </summary>
    internal Task<ShareableFile?> FindAsync(long trackId, CancellationToken token) =>
        database.ReadAsync(c => c.Query($"""
              SELECT f.id, f.path, f.size FROM track_file tf
              JOIN file f ON f.id=tf.file_id JOIN track t ON t.id=tf.track_id
              WHERE t.id=@track AND tf.is_primary=1 AND f.publish_state='published' AND t.state='active' AND {NotChanging}
              """, r => new ShareableFile(r.GetInt64(0), r.GetString(1), r.GetInt64(2)), ("@track", trackId)).FirstOrDefault(), token);

    /// <summary>
    /// Finds the track of a shared file. The path is only compared with the catalogue, no file is opened by it.
    /// </summary>
    internal Task<long?> TrackAtAsync(string path, CancellationToken token) =>
        database.ReadAsync(c => c.Scalar<long?>("""
              SELECT t.id FROM track_file tf
              JOIN file f ON f.id=tf.file_id JOIN track t ON t.id=tf.track_id
              WHERE f.path=@path AND tf.is_primary=1 AND f.publish_state='published' AND t.state='active' LIMIT 1
              """, ("@path", path)), token);
}
