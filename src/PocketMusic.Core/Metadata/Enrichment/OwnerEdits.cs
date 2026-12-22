using Microsoft.Data.Sqlite;
using PocketMusic.Core.Library.Data;

namespace PocketMusic.Core.Metadata.Enrichment;

/// <summary>
/// How many times the owner edited the tags of a file by hand. The outcome «kept» of the enrichment is also what a fix of untidy names leaves, so it
/// cannot tell an edit of the owner; this record can.
/// </summary>
internal static class OwnerEdits
{
    /// <summary>
    /// Records an edit of the owner inside the transaction that saves it.
    /// </summary>
    /// <param name="c">
    /// The open transaction of the writer.
    /// </param>
    /// <param name="fileId">
    /// The file.
    /// </param>
    /// <param name="now">
    /// The time, Unix milliseconds (UTC).
    /// </param>
    /// <param name="cover">
    /// Whether the owner chose the cover of the file with it.
    /// </param>
    public static void Record(SqliteConnection c, long fileId, long now, bool cover = false) => c.Execute(
        """
        INSERT INTO owner_edit (file_id, revision, cover, updated_at) VALUES (@f, 1, @cover, @now)
        ON CONFLICT (file_id) DO UPDATE SET revision = revision + 1, cover = max(cover, excluded.cover), updated_at = excluded.updated_at
        """, ("@f", fileId), ("@cover", cover), ("@now", now));

    /// <summary>
    /// The number of the last edit.
    /// </summary>
    /// <param name="c">
    /// An open connection.
    /// </param>
    /// <param name="fileId">
    /// The file.
    /// </param>
    /// <returns>
    /// 0 when the owner never edited the file.
    /// </returns>
    public static long RevisionOf(SqliteConnection c, long fileId) =>
        c.Scalar<long?>("SELECT revision FROM owner_edit WHERE file_id = @f", ("@f", fileId)) ?? 0;

    /// <summary>
    /// Keeps what the owner wrote apart from every other edit of the file, until a file has it.
    /// </summary>
    /// <param name="c">
    /// The connection.
    /// </param>
    /// <param name="fileId">
    /// The file.
    /// </param>
    /// <param name="tags">
    /// All the words of the owner no file has yet (JSON of <see cref="TagEdit"/>).
    /// </param>
    /// <param name="source">
    /// The SHA-256 of the file they are for, when it is known.
    /// </param>
    public static void Keep(SqliteConnection c, long fileId, string? tags, string? source) => c.Execute(
        "UPDATE owner_edit SET edit_tags = @t, edit_source = @s WHERE file_id = @f", ("@t", tags), ("@s", source), ("@f", fileId));

    /// <summary>
    /// The words of the owner are in the file, or it can carry none.
    /// </summary>
    /// <param name="c">
    /// The connection.
    /// </param>
    /// <param name="fileId">
    /// The file.
    /// </param>
    public static void Settle(SqliteConnection c, long fileId)
    {
        Keep(c, fileId, null, null);
        c.Execute("DELETE FROM owner_edit WHERE file_id = @f AND revision = 0", ("@f", fileId));
    }

    /// <summary>
    /// The owner asks for other names: the decision about the former ones is over. Words no file has yet stay until one has them, as revision 0, which
    /// stands against nothing.
    /// </summary>
    /// <param name="c">
    /// The connection.
    /// </param>
    /// <param name="fileId">
    /// The file.
    /// </param>
    public static void Reopen(SqliteConnection c, long fileId)
    {
        c.Execute("DELETE FROM owner_edit WHERE file_id = @f AND edit_tags IS NULL", ("@f", fileId));
        c.Execute("UPDATE owner_edit SET revision = 0 WHERE file_id = @f", ("@f", fileId));
    }
}
