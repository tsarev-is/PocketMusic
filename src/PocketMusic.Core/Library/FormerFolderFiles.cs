using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Library.Indexing;
using PocketMusic.Core.Platform;

namespace PocketMusic.Core.Library;

/// <summary>
/// Marks the files of a folder the owner no longer uses as missing: their songs stay in the lists in grey and do not play. Only the database
/// changes: the files stay where they are, likes, playlists and history keep the songs, and choosing that folder again brings them back.
/// </summary>
/// <param name="writer">
/// The database.
/// </param>
/// <param name="storage">
/// The folder in use.
/// </param>
/// <param name="events">
/// Tells the screens.
/// </param>
/// <param name="time">
/// The clock.
/// </param>
public sealed class FormerFolderFiles(LibraryDbWriter writer, IStorageAccess storage, LibraryEvents events, TimeProvider time)
{
    internal async Task RunAsync(CancellationToken token)
    {
        var library = Path.TrimEndingDirectorySeparator(Path.GetFullPath(storage.LibraryRoot)) + Path.DirectorySeparatorChar;
        var inbox = Path.TrimEndingDirectorySeparator(Path.GetFullPath(CollectionPaths.Inbox(storage.CollectionRoot))) + Path.DirectorySeparatorChar;

        // A song in the trash keeps its file: a copy of it in the new folder would otherwise be taken for it and go to the trash as well.
        const string former = """
            SELECT f.id FROM file f
            WHERE f.publish_state = 'published' AND substr(f.path, 1, length(@library)) <> @library AND NOT EXISTS (
                SELECT 1 FROM track_file tf JOIN track t ON t.id = tf.track_id WHERE tf.file_id = f.id AND t.state = 'trashed')
            """;
        var any = await writer.Database.ReadAsync(c => c.Scalar<long>($"SELECT EXISTS({former})", ("@library", library)) != 0, token).ConfigureAwait(false);
        if (any)
        {
            var now = time.GetUtcNow().ToUnixTimeMilliseconds();
            var tracks = await writer.ExecuteAsync(c =>
            {
                var gone = c.Query($"SELECT DISTINCT track_id FROM track_file WHERE file_id IN ({former})", row => row.GetInt64(0), ("@library", library));
                c.Execute($"UPDATE file SET publish_state = 'missing', missing_since = @now WHERE id IN ({former})", ("@library", library), ("@now", now));
                return gone;
            }, token).ConfigureAwait(false);
            events.Raise(new LibraryChange(tracks, LibraryChangeKind.Missing));
        }

        // What the library could not read there is looked at anew when the folder is chosen again.
        await writer.ExecuteAsync(c =>
        {
            foreach (var table in new[] { "scan_skip", "unsupported_file" })
            {
                c.Execute($"DELETE FROM {table} WHERE substr(path, 1, length(@library)) <> @library AND substr(path, 1, length(@inbox)) <> @inbox",
                    ("@library", library), ("@inbox", inbox));
            }
        }, token).ConfigureAwait(false);
    }
}
