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

    /// <summary>
    /// Lists primary published files, optionally including tracks hidden from the owner.
    /// </summary>
    internal Task<IReadOnlyList<ShareableFile>> ReadAsync(bool includeHidden, CancellationToken token) =>
        database.ReadAsync<IReadOnlyList<ShareableFile>>(c => c.Query(includeHidden
            ? """
              SELECT DISTINCT f.id, f.path, f.size FROM track_file tf
              JOIN file f ON f.id=tf.file_id JOIN track t ON t.id=tf.track_id
              WHERE tf.is_primary=1 AND f.publish_state='published' AND t.state='active'
              ORDER BY f.path
              """
            : "SELECT id,path,size FROM v_shareable_file ORDER BY path",
            r => new ShareableFile(r.GetInt64(0), r.GetString(1), r.GetInt64(2))), token);

    /// <summary>
    /// Finds the shared file of one track.
    /// </summary>
    internal Task<ShareableFile?> FindAsync(long trackId, CancellationToken token) =>
        database.ReadAsync(c => c.Query("""
              SELECT f.id, f.path, f.size FROM track_file tf
              JOIN file f ON f.id=tf.file_id JOIN track t ON t.id=tf.track_id
              WHERE t.id=@track AND tf.is_primary=1 AND f.publish_state='published' AND t.state='active'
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
