using Microsoft.Data.Sqlite;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Library.Indexing;
using PocketMusic.Core.Library.Import;
using PocketMusic.Core.Platform;

namespace PocketMusic.Core.Metadata.CoverArt;

internal static class CoverRestore
{
    internal static void Bind(SqliteConnection connection, IPublishFileSystem files, string appDirectory, CancellationToken token)
    {
        var ids = connection.Query("SELECT release_id FROM cover_origin WHERE app_managed=1", r => r.GetInt64(0));
        foreach (var id in ids)
        {
            token.ThrowIfCancellationRequested();
            if (CoverAlbum.Read(connection, id) is not { OriginSha256: { Length: 64 } sha } album ||
                !sha.All(char.IsAsciiHexDigit) ||
                connection.Scalar<long?>("SELECT artwork_id FROM cover_origin WHERE release_id=@id", ("@id", id)) is not { } artwork)
                continue;
            var asset = new[] { ".jpg", ".png", ".webp" }.Select(ext => Path.Combine(appDirectory, "cover-assets", sha + ext))
                .FirstOrDefault(path => Matches(files, path, sha));
            var copyName = album.CopyTarget ?? album.FolderFile;
            var copy = copyName is null ? null : album.Tracks.Select(t => Path.GetDirectoryName(t.Path))
                .OfType<string>().Distinct().Select(folder => Path.Combine(folder, Path.GetFileName(copyName)))
                .FirstOrDefault(path => Matches(files, path, sha));
            if ((asset ?? copy ?? CachedPath(album, appDirectory, files)) is { } path)
            {
                connection.Execute("UPDATE artwork SET source_kind='folder', source_path=@path WHERE id=@art",
                    ("@path", path), ("@art", artwork));
                connection.Execute("""
                    UPDATE cover_origin SET folder_file=@file, folder_sha256=CASE WHEN @file IS NULL THEN NULL ELSE sha256 END,
                        copy_target=NULL, available=1 WHERE release_id=@release
                    """,
                    ("@file", copy), ("@release", id));
            }
            else
            {
                connection.Execute("UPDATE cover_origin SET available=0, folder_file=NULL, folder_sha256=NULL, copy_target=NULL WHERE release_id=@release", ("@release", id));
                connection.Execute(
                    """
                    UPDATE file SET folder_artwork_id=NULL WHERE folder_artwork_id=@art AND id IN (
                        SELECT tf.file_id FROM track_file tf JOIN track t ON t.id=tf.track_id WHERE t.release_id=@release)
                    """, ("@art", artwork), ("@release", id));
            }
            LibraryIndexer.RecomputeReleaseArtwork(connection, id);
        }
    }

    private static string? CachedPath(CoverAlbum album, string appDirectory, IPublishFileSystem files)
    {
        var key = CoverArtClient.CacheFileKey(album.Provider, album.Reference, album.RequestedSize);
        if (key is null)
            return null;
        var keys = album is { Provider: "caa", RequestedSize: 500, Reference: { } mbid } && Guid.TryParse(mbid, out _)
            ? new[] { key, mbid } : [key];
        return keys.SelectMany(name => new[] { ".jpg", ".png", ".webp" }
                .Select(ext => Path.Combine(appDirectory, "covers", name + ext)))
            .FirstOrDefault(path => Matches(files, path, album.OriginSha256));
    }

    private static bool Matches(IPublishFileSystem files, string path, string? hash)
    {
        try
        {
            return hash is not null && files.GetStamp(path) is { Size: <= AlbumCoverPublisher.MaxCoverBytes } &&
                files.ComputeSha256(path) == hash;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }
}
