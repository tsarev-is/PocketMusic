using System.Text.Json;
using Microsoft.Data.Sqlite;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Library.Indexing;
using PocketMusic.Core.Library.Tags;
using PocketMusic.Core.Metadata.Enrichment;
using PocketMusic.Core.Platform;

namespace PocketMusic.Core.Library.Scanning;

/// <summary>
/// Gives a file the library read without its hash the hash of those very bytes. What is decided about a file is decided for that hash, so it must not be
/// the hash of another file that came to the same path with the same size and time.
/// </summary>
internal static class ScannedBytes
{
    /// <summary>
    /// Reads the hash, the tags and the sound of the file together and saves them together: a file that came in place of the one listed first is in the library
    /// with its own names, and never under the facts of the other.
    /// </summary>
    /// <param name="writer">
    /// The writer.
    /// </param>
    /// <param name="events">
    /// Tells the screens when the facts are other ones.
    /// </param>
    /// <param name="files">
    /// The file system.
    /// </param>
    /// <param name="reader">
    /// Reads the tags.
    /// </param>
    /// <param name="time">
    /// The clock.
    /// </param>
    /// <param name="fileId">
    /// The file.
    /// </param>
    /// <param name="path">
    /// Its path.
    /// </param>
    /// <param name="known">
    /// The size and the time the library read it with.
    /// </param>
    /// <param name="token">
    /// Gives up.
    /// </param>
    /// <returns>
    /// The SHA-256, or <see langword="null"/> when the library had other facts of the file before: what was decided from them is decided again.
    /// </returns>
    public static async Task<string?> NameAsync(LibraryDbWriter writer, LibraryEvents events, IPublishFileSystem files, TagReader reader, TimeProvider time, long fileId, string path,
        FileStamp known, CancellationToken token)
    {
        if (files.GetStamp(path) != known)
        {
            return null;
        }

        // The same bytes before and after the tags were read: the tags are theirs.
        var found = files.ComputeSha256(path);
        var sniff = reader.Sniff(path);
        if (sniff.Status != SniffStatus.Supported)
        {
            return null;
        }

        var tags = reader.Read(path, sniff);
        if (tags.ReadInterrupted || files.GetStamp(path) != known || files.ComputeSha256(path) != found)
        {
            return null;
        }

        var (named, outcome, assembled) = await writer.ExecuteAsync(c => Name(c, fileId, new FileFacts(path, known.Size, known.MtimeMs, sniff), tags, found,
            time.GetUtcNow().ToUnixTimeMilliseconds()), token).ConfigureAwait(false);
        if (outcome is not null)
        {
            LibraryIndexer.RaiseEvents(events, [outcome]);
        }

        LibraryIndexer.RaiseAssembled(events, assembled);
        return named;
    }

    private static (string? Named, IndexOutcome? Changed, IReadOnlyList<long> Assembled) Name(SqliteConnection c, long fileId, FileFacts facts, TagSnapshot tags, string sha, long now)
    {
        var row = c.Query(
            """
            SELECT f.tag_digest, f.codec, f.bitrate, f.sample_rate, f.channels, f.duration_ms, e.write_tags, e.write_source,
                EXISTS (SELECT 1 FROM file_analysis a WHERE a.file_id = f.id AND a.content_sha IS NULL AND a.fingerprint IS NOT NULL),
                a.source_path, a.sha256, a.mime, a.width, a.height
            FROM file f LEFT JOIN enrichment_item e ON e.file_id = f.id LEFT JOIN artwork a ON a.id = f.folder_artwork_id
            WHERE f.id = @f AND f.path = @p AND f.size = @size AND f.mtime = @mtime AND f.sha256 IS NULL AND f.publish_state = 'published'
            """,
            r => (Digest: r.GetStringOrNull(0), Sound: (r.GetStringOrNull(1), r.GetInt32OrNull(2), r.GetInt32OrNull(3), r.GetInt32OrNull(4), r.GetInt64OrNull(5)),
                Edit: r.GetStringOrNull(6), Source: r.GetStringOrNull(7), Heard: r.GetBoolean(8),
                Folder: r.GetStringOrNull(9) is { } folder ? new FolderArtwork(folder, new ArtworkFacts(r.GetString(10), r.GetString(11), r.GetInt32OrNull(12), r.GetInt32OrNull(13))) : null),
            ("@f", fileId), ("@p", facts.Path), ("@size", facts.Size), ("@mtime", facts.MtimeMs));
        if (row is not [var known])
        {
            return (null, null, []);
        }

        // What waits to be written into these very bytes is in the library already.
        var waits = known.Edit is not null && (known.Source is null || known.Source == sha);
        if (waits)
        {
            tags = (JsonSerializer.Deserialize(known.Edit!, TagEditJson.Default.TagEdit) ?? new TagEdit()).ApplyTo(tags);
        }

        // The library takes every fact from the bytes it names. A WebM has no names of its own: those of its download stay.
        var names = facts.Container.Container != ContainerKind.WebM;
        var request = new IndexRequest(facts with { FolderArtwork = known.Folder }, tags, sha, Provenance.LocalScan, KeepTrack: names && waits && known.Source == sha);
        var albums = CompilationAssembly.AlbumsOf(c, [request]);
        var outcome = LibraryIndexer.Index(c, request, now);
        var assembled = CompilationAssembly.Assemble(c, albums, now);
        if (outcome.FileId == fileId && known.Heard)
        {
            // The recording was heard in bytes nobody named: it is listened to again.
            c.Execute(
                """
                UPDATE file_analysis SET state = 'pending', generation = generation + 1, fingerprint = NULL, fp_duration_ms = NULL, analyzed_at = NULL,
                    acoustid_state = 'none', acoustid_recording_mbid = NULL, identity_by_fingerprint = 0
                WHERE file_id = @f
                """, ("@f", fileId));
        }

        var same = outcome.FileId == fileId && known.Sound == (facts.Container.Codec, tags.Bitrate, tags.SampleRate, tags.Channels, tags.DurationMs)
            && (!names || known.Digest == tags.Digest() || known.Digest == tags.EarlierDigest());
        return same ? (sha, null, assembled) : (null, outcome, assembled);
    }
}
