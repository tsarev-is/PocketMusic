using Microsoft.Data.Sqlite;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Library.SmartPlaylists;

namespace PocketMusic.Core.Library.Ui;

/// <summary>
/// A top-level playlist folder and the number of playlists it contains.
/// </summary>
public sealed record PlaylistFolder(long Id, string Name, int Count)
{
    /// <summary>
    /// The sort preference shared by folder pages and folder playback.
    /// </summary>
    public const string StateKey = "PlaylistFolderRef";
}

public sealed partial class PlaylistService
{
    /// <summary>
    /// Lists folders in their display order, including empty folders.
    /// </summary>
    public Task<List<PlaylistFolder>> FoldersAsync() => writer.Database.ReadAsync(c => c.Query("""
        SELECT f.id,f.name,count(p.id) FROM playlist_folder f LEFT JOIN playlist p ON p.folder_id=f.id
        GROUP BY f.id ORDER BY f.pos,f.id
        """, r => new PlaylistFolder(r.GetInt64(0), r.GetString(1), r.GetInt32(2))));

    /// <summary>
    /// Appends an empty folder and returns its ID.
    /// </summary>
    public async Task<long> CreateFolderAsync(string name)
    {
        var id = await writer.ExecuteAsync(c => c.Insert("""
            INSERT INTO playlist_folder(name,pos,created_at)
            SELECT @name,coalesce(max(pos)+1,0),@now FROM playlist_folder
            """, ("@name", Clean(name)), ("@now", Now)));
        Notify();
        return id;
    }

    /// <summary>
    /// Changes the display name of a playlist folder.
    /// </summary>
    public async Task RenameFolderAsync(long id, string name)
    {
        await writer.ExecuteAsync(c => c.Execute("UPDATE playlist_folder SET name=@name WHERE id=@id",
            ("@name", Clean(name)), ("@id", id)));
        Notify();
    }

    /// <summary>
    /// Moves an owner playlist into a folder or back to the root when the folder is null.
    /// </summary>
    public async Task SetFolderAsync(long id, long? folder)
    {
        await writer.ExecuteAsync(c => c.Execute("""
            UPDATE playlist SET folder_id=@folder WHERE id=@id AND kind IN ('manual','imported','smart')
            """, ("@folder", folder), ("@id", id)));
        Notify();
    }

    /// <summary>
    /// Collects playable tracks in folder display order, preserving repeated entries.
    /// </summary>
    public Task<List<long>> FolderTracksAsync(long folder) => writer.Database.ReadAsync(c =>
    {
        var result = new List<long>();
        var state = ListStateStore.Read(c, PlaylistFolder.StateKey, SortCatalog.Default(Section.Playlists));
        var page = new ListQuery(new(Section.Playlists, state, PlaylistFolder: folder));
        var members = c.Query("SELECT id" + page.From + page.Order, r => r.GetInt64(0), page.Parameters);
        foreach (var id in members)
        {
            if (SmartRuleCompiler.Load(c, id, time) is { } smart)
            {
                result.AddRange(smart.Tracks(c));
                continue;
            }
            var sql = new ListQuery(new(Section.Tracks, new(ListSort.Position), Playlist: id));
            result.AddRange(c.Query("SELECT id" + sql.From + " WHERE status='visible'" + sql.Order,
                r => r.GetInt64(0), sql.Parameters));
        }
        return result;
    });

    /// <summary>
    /// Moves the contents to the root and returns an undo operation for the deleted folder.
    /// </summary>
    public async Task<LibraryUndo> DeleteFolderAsync(long id)
    {
        var restore = await writer.ExecuteAsync<Action<SqliteConnection>>(c =>
        {
            var folder = c.Query("SELECT name,pos,created_at FROM playlist_folder WHERE id=@id",
                r => (Name: r.GetString(0), Pos: r.GetInt64(1), Created: r.GetInt64(2)), ("@id", id)).Single();
            var members = c.Query("SELECT id FROM playlist WHERE folder_id=@id", r => r.GetInt64(0), ("@id", id));
            c.Execute("DELETE FROM playlist_folder WHERE id=@id", ("@id", id));
            return db =>
            {
                db.Execute("INSERT INTO playlist_folder(id,name,pos,created_at) VALUES(@id,@name,@pos,@created)",
                    ("@id", id), ("@name", folder.Name), ("@pos", folder.Pos), ("@created", folder.Created));
                foreach (var playlist in members)
                    db.Execute("UPDATE playlist SET folder_id=@folder WHERE id=@id AND folder_id IS NULL",
                        ("@folder", id), ("@id", playlist));
            };
        });
        Notify();
        return Undo(restore);
    }
}
