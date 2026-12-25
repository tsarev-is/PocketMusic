using System.Globalization;
using Microsoft.Data.Sqlite;
using PocketMusic.Core.Library.Data;

namespace PocketMusic.Core.Sync;

/// <summary>
/// The notes about what the owner changed, which triggers of the library write. All of it runs inside the transaction of the change itself.
/// </summary>
internal static class SyncChanges
{
    internal const string Track = "track";
    internal const string Feedback = "feedback";
    internal const string Thumb = "thumb";
    internal const string Tags = "tags";
    internal const string Playlist = "playlist";

    /// <summary>
    /// The time and the device of a change.
    /// </summary>
    internal sealed record Note(long At, string? Origin);

    private static string Text(object key) => Convert.ToString(key, CultureInfo.InvariantCulture)!;

    /// <summary>
    /// Notes that a decision came from another device, with the time its owner made it.
    /// </summary>
    /// <param name="c">
    /// The transaction.
    /// </param>
    /// <param name="kind">
    /// What was changed.
    /// </param>
    /// <param name="key">
    /// Its key.
    /// </param>
    /// <param name="peer">
    /// The ID of the device.
    /// </param>
    /// <param name="at">
    /// The time in the clock of this device.
    /// </param>
    /// <param name="gone">
    /// Whether it was removed.
    /// </param>
    public static void Stamp(SqliteConnection c, string kind, object key, string? peer, long at, bool gone = false)
    {
        var former = c.Query("SELECT files, sounds FROM sync_change WHERE kind = @k AND key = @key", r => (Files: r.GetStringOrNull(0), Sounds: r.GetStringOrNull(1)),
            ("@k", kind), ("@key", Text(key))).FirstOrDefault();
        c.Execute("DELETE FROM sync_change WHERE kind = @k AND key = @key", ("@k", kind), ("@key", Text(key)));
        c.Execute("INSERT INTO sync_change (kind, key, at, gone, origin, files, sounds) VALUES (@k, @key, @at, @gone, @p, @files, @sounds)", ("@k", kind), ("@key", Text(key)),
            ("@at", at), ("@gone", gone), ("@p", peer), ("@files", former.Files), ("@sounds", former.Sounds));
    }

    /// <summary>
    /// Takes over the time of a decision both devices had already. This is no change: it keeps its place in the order, so a third device does not
    /// take it for one.
    /// </summary>
    /// <param name="c">
    /// The transaction.
    /// </param>
    /// <param name="kind">
    /// What was decided.
    /// </param>
    /// <param name="key">
    /// Its key.
    /// </param>
    /// <param name="at">
    /// The time in the clock of this device.
    /// </param>
    /// <param name="gone">
    /// Whether it stands removed.
    /// </param>
    public static void Retime(SqliteConnection c, string kind, object key, long at, bool gone = false)
    {
        c.Execute("UPDATE sync_change SET at = @at WHERE kind = @k AND key = @key", ("@k", kind), ("@key", Text(key)), ("@at", at));
        // Without a note it is older than every sync, and stays so.
        c.Execute(
            """
            INSERT INTO sync_change (seq, kind, key, at, gone) SELECT min(0, coalesce((SELECT min(seq) FROM sync_change), 0)) - 1, @k, @key, @at, @gone
            WHERE NOT EXISTS (SELECT 1 FROM sync_change WHERE kind = @k AND key = @key)
            """, ("@k", kind), ("@key", Text(key)), ("@at", at), ("@gone", gone));
    }

    /// <summary>
    /// Notes a decision the owner made here now.
    /// </summary>
    /// <param name="c">
    /// The transaction.
    /// </param>
    /// <param name="kind">
    /// What was decided.
    /// </param>
    /// <param name="key">
    /// Its key.
    /// </param>
    /// <param name="at">
    /// The time.
    /// </param>
    public static void Decided(SqliteConnection c, string kind, object key, long at) =>
        c.Execute("INSERT INTO sync_note (kind, key, at, gone) VALUES (@k, @key, @at, 0)", ("@k", kind), ("@key", Text(key)), ("@at", at));

    /// <summary>
    /// Whether this library notes changes: some of its code also runs while an older one is brought up to date.
    /// </summary>
    /// <param name="c">
    /// The transaction.
    /// </param>
    /// <returns>
    /// Whether there are notes.
    /// </returns>
    public static bool IsNoted(SqliteConnection c) => c.Scalar<long>("SELECT count(*) FROM sqlite_master WHERE type = 'table' AND name = 'sync_change'") != 0;

    /// <summary>
    /// Something takes the place of another row and has its decision too: the later one of the two times stays.
    /// </summary>
    /// <param name="c">
    /// The transaction.
    /// </param>
    /// <param name="kind">
    /// What was decided.
    /// </param>
    /// <param name="from">
    /// The key of the row before.
    /// </param>
    /// <param name="to">
    /// The key of the one that stays.
    /// </param>
    public static void Carry(SqliteConnection c, string kind, object from, object to)
    {
        if (Text(from) != Text(to) && IsNoted(c))
        {
            c.Execute(
                """
                UPDATE sync_change SET key = '~' WHERE kind = @k AND key = @to AND gone = 0
                    AND at < (SELECT at FROM sync_change WHERE kind = @k AND key = @from AND gone = 0);
                DELETE FROM sync_change WHERE kind = @k AND key = '~';
                INSERT INTO sync_change (kind, key, at, origin) SELECT kind, @to, at, origin FROM sync_change WHERE kind = @k AND key = @from AND gone = 0
                    AND NOT EXISTS (SELECT 1 FROM sync_change WHERE kind = @k AND key = @to);
                """, ("@k", kind), ("@from", Text(from)), ("@to", Text(to)));
        }
    }

    /// <summary>
    /// Changes a playlist without making it a later word of the owner.
    /// </summary>
    /// <param name="c">
    /// The transaction.
    /// </param>
    /// <param name="playlist">
    /// The number of the playlist.
    /// </param>
    /// <param name="change">
    /// The change.
    /// </param>
    public static void KeepPlaylistTime(SqliteConnection c, long playlist, Action change)
    {
        var (uid, modified) = c.Query("SELECT uid, modified_at FROM playlist WHERE id = @id", r => (r.GetStringOrNull(0), r.GetInt64(1)), ("@id", playlist)).FirstOrDefault();
        var former = c.Query("SELECT seq, at, origin FROM sync_change WHERE kind = 'playlist' AND key = @u", r => ((long Seq, long At, string? Origin)?)(r.GetInt64(0), r.GetInt64(1), r.GetStringOrNull(2)),
            ("@u", uid)).FirstOrDefault();
        change();
        if (uid is null)
            return;
        c.Execute("DELETE FROM sync_change WHERE kind = 'playlist' AND key = @u", ("@u", uid));
        if (former is { } note)
            c.Execute("INSERT INTO sync_change (seq, kind, key, at, origin) VALUES (@s, 'playlist', @u, @at, @o)", ("@s", note.Seq), ("@u", uid), ("@at", note.At), ("@o", note.Origin));
        else
            Retime(c, Playlist, uid, modified);
    }

    /// <summary>
    /// Whether the owner changed it here after the library was read for a sync: the plan does not know of it, the next one will.
    /// </summary>
    /// <param name="c">
    /// The transaction.
    /// </param>
    /// <param name="kind">
    /// What is to be changed.
    /// </param>
    /// <param name="key">
    /// Its key.
    /// </param>
    /// <param name="top">
    /// The number of the last change that was read.
    /// </param>
    /// <returns>
    /// Whether it has to stay as it is.
    /// </returns>
    public static bool IsNewer(SqliteConnection c, string kind, object key, long top) => c.Scalar<long>(
        "SELECT EXISTS (SELECT 1 FROM sync_change WHERE kind = @k AND key = @key AND seq > @top AND origin IS NULL)",
        ("@k", kind), ("@key", Text(key)), ("@top", top)) != 0;

    /// <summary>
    /// Reads when the tags of a file were corrected.
    /// </summary>
    /// <param name="c">
    /// The transaction.
    /// </param>
    /// <param name="file">
    /// The file.
    /// </param>
    /// <returns>
    /// The note, or <c>null</c> when they never were.
    /// </returns>
    public static Note? TagsOf(SqliteConnection c, long file) => c.Query("SELECT at, origin FROM sync_change WHERE kind = 'tags' AND key = @f",
        r => new Note(r.GetInt64(0), r.GetStringOrNull(1)), ("@f", Text(file))).FirstOrDefault();

    /// <summary>
    /// Puts the note of before back: the correction came to nothing.
    /// </summary>
    /// <param name="c">
    /// The transaction.
    /// </param>
    /// <param name="file">
    /// The file.
    /// </param>
    /// <param name="former">
    /// The note of before.
    /// </param>
    public static void PutBack(SqliteConnection c, long file, Note? former)
    {
        if (former is null)
            c.Execute("DELETE FROM sync_change WHERE kind = 'tags' AND key = @f", ("@f", Text(file)));
        else
            Stamp(c, Tags, file, former.Origin, former.At);
    }
}
