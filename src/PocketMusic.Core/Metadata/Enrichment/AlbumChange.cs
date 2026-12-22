using System.Text.Json;
using Microsoft.Data.Sqlite;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Library.Tags;

namespace PocketMusic.Core.Metadata.Enrichment;

/// <summary>
/// How a try to carry out a change of an album ended.
/// </summary>
internal enum AlbumRun
{
    /// <summary>
    /// The files and the library are changed.
    /// </summary>
    Done,

    /// <summary>
    /// A track plays, a peer receives a file, or the collection cannot be read: the change waits. Either nothing is changed, or the library has the new
    /// files already and the rest of the old ones is still to go.
    /// </summary>
    Busy,

    /// <summary>
    /// A file is not what the change was made for any more: the change is given up, nothing is changed.
    /// </summary>
    Cancelled,

    /// <summary>
    /// The disk refused: nothing is changed, the change is tried again.
    /// </summary>
    Failed,
}

/// <summary>
/// One file of a planned change of an album.
/// </summary>
/// <param name="FileId">
/// The file.
/// </param>
/// <param name="Path">
/// The path it has now.
/// </param>
/// <param name="Target">
/// The path it gets.
/// </param>
/// <param name="Edit">
/// The tags it gets.
/// </param>
internal sealed record AlbumChangeFile(long FileId, string Path, string Target, TagEdit Edit)
{
    /// <summary>
    /// The disc of its place.
    /// </summary>
    public int? Disc { get; init; }

    /// <summary>
    /// The number of its place.
    /// </summary>
    public int? Position { get; init; }

    /// <summary>
    /// How it was matched with its place.
    /// </summary>
    public string? Evidence { get; init; }

    /// <summary>
    /// The better copy of the same track.
    /// </summary>
    public long? LesserOf { get; init; }

    /// <summary>
    /// The SHA-256 of the bytes the change was decided from; another file at the path ends the change.
    /// </summary>
    public string? Source { get; init; }
}

/// <summary>
/// A change of several files of an album that happens as one.
/// </summary>
/// <param name="Kind">
/// <see cref="Regroup"/> or <see cref="Cover"/>.
/// </param>
/// <param name="Files">
/// The files.
/// </param>
internal sealed record AlbumChangePlan(string Kind, IReadOnlyList<AlbumChangeFile> Files)
{
    /// <summary>
    /// The tags, the order and the places of the tracks of an album.
    /// </summary>
    public const string Regroup = "regroup";

    /// <summary>
    /// The picture of an album in its files.
    /// </summary>
    public const string Cover = "cover";

    /// <summary>
    /// Whether the app decided it by itself.
    /// </summary>
    public bool Automatic { get; init; } = true;

    /// <summary>
    /// The change this one takes back.
    /// </summary>
    public long? UndoOf { get; init; }

    /// <summary>
    /// The key of the import or folder it was found in.
    /// </summary>
    public string? Cohort { get; init; }

    /// <summary>
    /// The album of the library, when it is known before the change.
    /// </summary>
    public long? ReleaseId { get; init; }

    /// <summary>
    /// The edition.
    /// </summary>
    public string? ReleaseMbid { get; init; }

    /// <summary>
    /// The release group.
    /// </summary>
    public string? GroupMbid { get; init; }

    /// <summary>
    /// The title of the album.
    /// </summary>
    public string? Title { get; init; }

    /// <summary>
    /// The artist of the album.
    /// </summary>
    public string? Artist { get; init; }

    /// <summary>
    /// The tracks of the edition the library has.
    /// </summary>
    public int Matched { get; init; }

    /// <summary>
    /// The tracks of the edition.
    /// </summary>
    public int Total { get; init; }

    /// <summary>
    /// Stores the change; <see cref="FileRewriter.RunAlbumAsync"/> carries it out.
    /// </summary>
    /// <param name="c">
    /// The connection of the writer.
    /// </param>
    /// <param name="now">
    /// The time, Unix milliseconds.
    /// </param>
    /// <returns>
    /// The number of the change.
    /// </returns>
    public long Save(SqliteConnection c, long now)
    {
        var id = c.Insert(
            """
            INSERT INTO album_change (kind, state, automatic, undo_of, cohort, release_id, release_mbid, group_mbid, title, artist, matched, total, created_at, updated_at)
            VALUES (@kind, 'planned', @auto, @undo, @cohort, @release, @mbid, @group, @title, @artist, @matched, @total, @now, @now)
            """,
            ("@kind", Kind), ("@auto", Automatic ? 1 : 0), ("@undo", UndoOf), ("@cohort", Cohort), ("@release", ReleaseId), ("@mbid", ReleaseMbid),
            ("@group", GroupMbid), ("@title", Title), ("@artist", Artist), ("@matched", Matched), ("@total", Total), ("@now", now));
        foreach (var file in Files)
        {
            c.Execute(
                """
                INSERT INTO album_change_member (change_id, file_id, disc, position, evidence, lesser_of, edit, old_path, new_path, source_sha)
                VALUES (@c, @f, @disc, @position, @evidence, @lesser, @edit, @old, @new,
                    coalesce(@source, (SELECT sha256 FROM file WHERE id = @f)))
                """,
                ("@c", id), ("@f", file.FileId), ("@disc", file.Disc), ("@position", file.Position), ("@evidence", file.Evidence), ("@lesser", file.LesserOf),
                ("@edit", JsonSerializer.Serialize(file.Edit, TagEditJson.Default.TagEdit)), ("@old", file.Path), ("@new", file.Target), ("@source", file.Source));
        }

        return id;
    }
}

/// <summary>
/// The rules about the files an automatic change of an album leaves alone.
/// </summary>
internal static class AlbumChangeRules
{
    /// <summary>
    /// The SQL condition that the owner edited the tags of file <c>f</c>, left its names as they are («Оставить как есть») or took a fix of them back.
    /// </summary>
    public const string OwnerKeeps =
        """
        (EXISTS (SELECT 1 FROM owner_edit o WHERE o.file_id = f.id AND o.revision > 0)
         OR EXISTS (SELECT 1 FROM tidy_name n WHERE n.file_id = f.id AND (n.state IN ('kept', 'undone') OR n.undo_pending = 1)))
        """;

    /// <summary>
    /// The condition that the owner decided about the file <c>f</c>: they edited its tags, left its names as they are, or took back a change of its album.
    /// </summary>
    public const string OwnerDecided =
        $"""
        (EXISTS (SELECT 1 FROM enrichment_item e LEFT JOIN tidy_name n ON n.file_id = e.file_id
             WHERE e.file_id = f.id AND e.outcome = 'kept' AND coalesce(n.owns_item, 0) = 0)
         OR {OwnerKeeps}
         OR EXISTS (SELECT 1 FROM album_change_member m JOIN album_change g ON g.id = m.change_id
             WHERE m.file_id = f.id AND g.kind = 'regroup' AND g.undo_of IS NULL AND g.decision IN ('kept', 'undone')))
        """;

    /// <summary>
    /// The condition that the write <c>e</c> of a file waits for its tidied name alone, which a file of the same name has: a place in an album gives it another.
    /// </summary>
    public const string NameWaits =
        """
        (e.write_state = 'pending' AND json_extract(e.write_tags, '$.targetPath') IS NOT NULL AND json_extract(e.write_tags, '$.tidy')
         AND NOT EXISTS (SELECT 1 FROM json_each(e.write_tags) j WHERE j.key NOT IN ('targetPath', 'tidy') AND NOT (j.key = 'removeCover' AND j.type = 'false')))
        """;

    /// <summary>
    /// Tells whether the owner decided about a file.
    /// </summary>
    /// <param name="c">
    /// A connection of the library.
    /// </param>
    /// <param name="fileId">
    /// The file.
    /// </param>
    /// <returns>
    /// <see langword="true"/> when an automatic change leaves the file alone.
    /// </returns>
    public static bool IsDecided(SqliteConnection c, long fileId) =>
        c.Scalar<long>($"SELECT EXISTS (SELECT 1 FROM file f WHERE f.id = @f AND {OwnerDecided})", ("@f", fileId)) == 1;

    /// <summary>
    /// What is left of the undo of tidied names after the album of the file was gathered: the names go back, the album and the place stay.
    /// </summary>
    /// <param name="undo">
    /// The undo of the names.
    /// </param>
    /// <returns>
    /// The undo without the album.
    /// </returns>
    public static TagEdit WithoutAlbum(TagEdit undo)
    {
        string[] album = ["album", "albumArtist", "date", "track", "trackTotal", "disc", "discTotal", TagEdit.ReleaseIdentity, TagEdit.AlbumArtistIdentity];
        var clear = undo.Clear?.Where(field => !album.Contains(field)).ToList();
        return undo with
        {
            Album = null, AlbumArtist = null, Date = null, TrackNumber = null, TrackTotal = null, DiscNumber = null, DiscTotal = null, Compilation = null,
            ReleaseMbid = null, ReleaseGroupMbid = null, ReleaseType = null, AlbumArtistMbid = null, CreditedAlbumArtists = null, TargetPath = null,
            Clear = clear is { Count: > 0 } ? clear : null,
        };
    }
}
