using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using PocketMusic.Core.DataSafety.Restore;
using PocketMusic.Core.Library;
using PocketMusic.Core.Library.Data;

namespace PocketMusic.Core.Metadata.Enrichment;

/// <summary>
/// What the owner wrote by hand and no file has yet, in a backup: the words, the file they are for and the pictures they put into it. The pictures wait in
/// the private folder of this phone, so the backup carries them itself, in a table that only a backup has.
/// </summary>
internal static class OwnerEditBackup
{
    /// <summary>
    /// The table of the pictures. The library never has it: a backup gets it when it is made and a restore drops it.
    /// </summary>
    public const string AssetTable = "owner_edit_asset";

    /// <summary>
    /// The private folder of the pictures the owner chose, inside the folder no system backup copies.
    /// </summary>
    public const string CoverFolder = "owner-covers";

    /// <summary>
    /// Puts the pictures of the waiting edits into the copy a backup is made of.
    /// </summary>
    /// <param name="copy">
    /// The copy of the library.
    /// </param>
    public static void Collect(SqliteConnection copy)
    {
        copy.Execute($"CREATE TABLE {AssetTable} (name TEXT PRIMARY KEY, data BLOB NOT NULL)");
        foreach (var (_, edit) in Waiting(copy))
        {
            foreach (var path in edit.PicturePaths)
            {
                if (Read(path) is { } picture)
                {
                    copy.Execute($"INSERT OR IGNORE INTO {AssetTable} (name, data) VALUES (@n, @d)", ("@n", Path.GetFileName(path)), ("@d", picture));
                }
            }
        }
    }

    /// <summary>
    /// Brings the pictures back to the private folder and puts the edits in line for their files again. Nothing the backup says about places on this phone is
    /// taken as it is: a picture goes into the one folder under the name of its own hash, and a file only into the library.
    /// </summary>
    /// <param name="c">
    /// The database that is being restored, with its files already bound.
    /// </param>
    /// <param name="folder">
    /// The private folder of the pictures.
    /// </param>
    /// <param name="libraryRoot">
    /// <c>Library/</c> of this phone.
    /// </param>
    /// <param name="now">
    /// The time, Unix milliseconds (UTC).
    /// </param>
    /// <returns>
    /// How many edits wait without a picture they had: it was not in the backup.
    /// </returns>
    public static int Restore(SqliteConnection c, string folder, string libraryRoot, long now)
    {
        if (!Has("owner_edit"))
        {
            return 0;
        }

        var hasAssets = Has(AssetTable);
        var lost = 0;
        using var transaction = c.BeginTransaction();
        foreach (var (fileId, edit) in Waiting(c))
        {
            var here = edit with
            {
                CoverPath = Bring(edit.CoverPath),
                Pictures = edit.Pictures?.Select(Bring).OfType<string>().ToList(),
                FormerCover = edit.FormerCover is { } former && Bring(former.Path) is { } path ? former with { Path = path } : null,
                TargetPath = edit.TargetPath is { } target && FileBinder.Rebase(target, libraryRoot) is { } rebased
                    && CollectionPaths.IsInLibrary(rebased, libraryRoot, checkLinks: true) ? rebased : null,
            };
            if (here.PicturePaths.Count() != edit.PicturePaths.Count())
            {
                // Without its picture the edit leaves the cover of the file alone; the words are still written.
                here = here with { CoverPath = null, CoverSha256 = null, Pictures = null, FormerCover = null };
                lost++;
            }

            c.Execute("UPDATE owner_edit SET edit_tags = @t WHERE file_id = @f", ("@t", JsonSerializer.Serialize(here, TagEditJson.Default.TagEdit)), ("@f", fileId));
        }

        // The row of the work belongs to the phone that made the backup, and the rewriter goes by it. The tags of a file that takes none have no work: they
        // stay with the library as they are.
        c.Execute(
            """
            INSERT INTO enrichment_item (file_id, outcome, write_state, write_tags, write_source, created_at, updated_at)
            SELECT file_id, 'kept', 'pending', edit_tags, edit_source, @now, @now FROM owner_edit WHERE edit_tags IS NOT NULL
            ON CONFLICT (file_id) DO UPDATE SET outcome = 'kept', write_state = 'pending', write_tags = excluded.write_tags, write_source = excluded.write_source
            WHERE enrichment_item.write_state IS NOT NULL OR enrichment_item.write_tags IS NULL
            """, ("@now", now));
        c.Execute($"DROP TABLE IF EXISTS {AssetTable}");
        transaction.Commit();
        return lost;

        bool Has(string table) => c.Scalar<long>("SELECT count(*) FROM sqlite_master WHERE type = 'table' AND name = @t", ("@t", table)) != 0;

        string? Bring(string? path)
        {
            // The separator of the phone that made the backup is the one of this phone: both are Android.
            var name = Path.GetFileName(path);
            if (!hasAssets || string.IsNullOrEmpty(name) || c.Query($"SELECT data FROM {AssetTable} WHERE name = @n", r => r.GetFieldValue<byte[]>(0), ("@n", name)).FirstOrDefault() is not { } data
                || !name.StartsWith(Convert.ToHexStringLower(SHA256.HashData(data)) + ".", StringComparison.Ordinal))
            {
                return null;
            }

            Directory.CreateDirectory(folder);
            var place = Path.Combine(folder, name);
            var part = place + ".tmp";
            File.WriteAllBytes(part, data);
            File.Move(part, place, overwrite: true);
            return place;
        }
    }

    private static List<(long File, TagEdit Edit)> Waiting(SqliteConnection c) => [.. c
        .Query("SELECT file_id, edit_tags FROM owner_edit WHERE edit_tags IS NOT NULL", r => (File: r.GetInt64(0), Json: r.GetString(1)))
        .Select(row => (row.File, Edit: TagEdit.Parse(row.Json))).Where(row => row.Edit is not null).Select(row => (row.File, row.Edit!))];

    private static byte[]? Read(string path)
    {
        try
        {
            return File.ReadAllBytes(path);
        }
        catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException)
        {
            // The picture is gone from this phone too: the words are kept without it.
            return null;
        }
    }
}
