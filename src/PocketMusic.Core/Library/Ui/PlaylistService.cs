using Microsoft.Data.Sqlite;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Library.SmartPlaylists;
using PocketMusic.Core.Playback;
using PocketMusic.Core.Playback.Journal;
using PocketMusic.Core.Text;

namespace PocketMusic.Core.Library.Ui;

/// <summary>
/// Counts inserted tracks and tracks already present.
/// </summary>
public sealed record AddResult(int Added, int Existing);
/// <summary>
/// Identifies a track, its zero-based position and its addition time.
/// </summary>
public sealed record PlaylistItem(long Track, int Position, long? Added, bool Missing = false, string? Artist = null, string? Title = null, string? Album = null, string? VideoId = null)
{
    public long EntryId { get; init; }
    internal string? LegacyBatch { get; init; }
}
/// <summary>
/// Owns a single-use undo operation and any temporary files retained for it.
/// </summary>
public sealed class LibraryUndo(Func<Task> undo, Action? discard = null) : IDisposable
{
    private Func<Task>? pending = undo;
    /// <summary>
    /// Applies the saved change once.
    /// </summary>
    public Task UndoAsync() => Interlocked.Exchange(ref pending, null)?.Invoke() ?? Task.CompletedTask;
    /// <summary>
    /// Discards an unused undo and releases its temporary files.
    /// </summary>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref pending, null) != null) discard?.Invoke();
    }
}

/// <summary>
/// Serializes manual playlist mutations and notifies listeners after commit.
/// </summary>
public sealed partial class PlaylistService(LibraryDbWriter writer, TimeProvider time, DatabaseContinuePlaylistSource? resume = null) : IPlaylistRepository
{
    /// <summary>
    /// Raised after a playlist or its membership changes.
    /// </summary>
    public event Action? Changed;
    private long Now => time.GetUtcNow().ToUnixTimeMilliseconds();

    async Task IPlaylistRepository.CreateAsync(string name, IReadOnlyList<long> trackIds) => await CreateAsync(name, trackIds);

    /// <summary>
    /// Creates a named playlist and optionally populates it in display order.
    /// </summary>
    public async Task<long> CreateAsync(string name, IReadOnlyList<long>? tracks = null)
    {
        name = Clean(name);
        var id = await writer.ExecuteAsync(c =>
        {
            var id = c.Insert("INSERT INTO playlist(name,name_norm,created_at,modified_at) VALUES(@name,@norm,@now,@now)",
                ("@name", name), ("@norm", NameNormalizer.Normalize(name)), ("@now", Now));
            Add(c, id, tracks ?? []);
            return id;
        });
        Notify();
        return id;
    }

    /// <summary>
    /// Appends tracks in the supplied order, skipping existing members.
    /// </summary>
    public async Task<AddResult> AddAsync(long id, IReadOnlyList<long> tracks)
    {
        var result = await writer.ExecuteAsync(c => Add(c, id, tracks));
        if (result.Added > 0) Notify();
        return result;
    }

    private AddResult Add(SqliteConnection c, long id, IReadOnlyList<long> tracks)
    {
        if (c.Scalar<string>("SELECT kind FROM playlist WHERE id=@id", ("@id", id)) == "smart")
            throw new InvalidOperationException("Smart playlists have no editable entries.");
        var pos = c.Scalar<int>("SELECT coalesce(max(pos)+1,0) FROM playlist_item WHERE playlist_id=@id", ("@id", id));
        var added = 0;
        foreach (var track in tracks)
        {
            if (c.Scalar<long>("SELECT COUNT(*) FROM playlist_item WHERE playlist_id=@id AND track_id=@track", ("@id", id), ("@track", track)) > 0)
            {
                continue;
            }

            added += c.Execute(
                "INSERT INTO playlist_item(playlist_id,pos,track_id,added_at) VALUES(@id,@pos,@track,@now)",
                ("@id", id), ("@pos", pos + added), ("@track", track), ("@now", Now));
        }
        if (added > 0) Touch(c, id);
        return new(added, tracks.Count - added);
    }

    /// <summary>
    /// Returns the most recently modified matching playlist.
    /// </summary>
    public Task<long?> FindByNameAsync(string name) => writer.Database.ReadAsync(c => c.Scalar<long?>(
        "SELECT id FROM playlist WHERE name=@name AND kind='manual' ORDER BY modified_at DESC,id DESC LIMIT 1", ("@name", name)));

    /// <summary>
    /// Reads members in the saved playback order.
    /// </summary>
    public Task<List<PlaylistItem>> ItemsAsync(long id) => writer.Database.ReadAsync(c =>
        SmartRuleCompiler.Load(c, id, time) is { } smart
            ? smart.Tracks(c).Select((track, index) => new PlaylistItem(track, index, null)).ToList()
            : Items(c, id));

    /// <summary>
    /// Moves a member to a zero-based playlist position.
    /// </summary>
    public Task MoveAsync(long id, long track, int position) => MoveCoreAsync(id, row => !row.Missing && row.Track == track, position);

    public Task MoveEntryAsync(long id, long entry, int position) => MoveCoreAsync(id, row => row.EntryId == entry, position);

    private async Task MoveCoreAsync(long id, Func<PlaylistItem, bool> select, int position)
    {
        await writer.ExecuteAsync(c =>
        {
            var rows = Items(c, id);
            var item = rows.FirstOrDefault(select);
            if (item == null) return;
            // Dropped where it was, it is no change: a sync would take it for a later word than one made on the other device.
            if (rows.IndexOf(item) == Math.Clamp(position, 0, rows.Count - 1)) return;
            rows.Remove(item);
            rows.Insert(Math.Clamp(position, 0, rows.Count), item);
            Rewrite(c, id, rows);
            Touch(c, id);
        });
        Notify();
    }

    /// <summary>
    /// Removes the selected members and captures their positions for undo.
    /// </summary>
    public Task<LibraryUndo> RemoveAsync(long id, IReadOnlyCollection<long> ids)
    {
        var selected = ids.ToHashSet();
        return RemoveCoreAsync(id, row => !row.Missing && selected.Contains(row.Track));
    }

    public Task<LibraryUndo> RemoveEntriesAsync(long id, IReadOnlyCollection<long> ids)
    {
        var selected = ids.ToHashSet();
        return RemoveCoreAsync(id, row => selected.Contains(row.EntryId));
    }

    private async Task<LibraryUndo> RemoveCoreAsync(long id, Func<PlaylistItem, bool> select)
    {
        var removed = await writer.ExecuteAsync(c =>
        {
            var rows = Items(c, id);
            var deleted = rows.Where(select).ToList();
            foreach (var row in deleted)
                SetRemoved(c, id, row, removed: true);
            Rewrite(c, id, rows.Except(deleted));
            Touch(c, id);
            return deleted;
        });
        Notify();
        return Undo(c =>
        {
            var rows = Items(c, id);
            if (c.Scalar<long>("SELECT COUNT(*) FROM playlist WHERE id=@id", ("@id", id)) == 0)
                return;
            foreach (var row in removed.Where(r => rows.All(x => x.EntryId != r.EntryId)))
            {
                rows.Insert(Math.Min(row.Position, rows.Count), row);
                SetRemoved(c, id, row, removed: false);
            }
            Rewrite(c, id, rows);
            Touch(c, id);
        });
    }

    /// <summary>
    /// Updates the name, description and cover of a manual playlist.
    /// </summary>
    public async Task EditAsync(long id, string name, string? description, string? cover)
    {
        name = Clean(name);
        // The editor gives an empty text where there is no description.
        description = string.IsNullOrWhiteSpace(description) ? null : description;
        // A picture alone does not make the playlist a later one: its list and its names are what they were.
        await writer.ExecuteAsync(c => c.Execute("""
            UPDATE playlist SET cover_path=@cover WHERE id=@id AND cover_path IS NOT @cover;
            UPDATE playlist SET name=@name,name_norm=@norm,description=@description,modified_at=@now WHERE id=@id
                AND (name IS NOT @name OR nullif(description, '') IS NOT @description)
            """, ("@id", id), ("@name", name), ("@norm", NameNormalizer.Normalize(name)), ("@description", description),
            ("@cover", cover), ("@now", Now)));
        Notify();
    }

    /// <summary>
    /// Whether «Не учитывать в рекомендациях» is on for a playlist.
    /// </summary>
    /// <param name="id">
    /// The playlist.
    /// </param>
    /// <returns>
    /// <see langword="true"/> when its listens and its order say nothing about the taste.
    /// </returns>
    public Task<bool> IsExcludedAsync(long id) => writer.Database.ReadAsync(c =>
        c.Scalar<long>("SELECT exclude_from_recs FROM playlist WHERE id=@id", ("@id", id)) != 0);

    /// <summary>
    /// Switches «Не учитывать в рекомендациях». The listens stay in the history; triggers mark what the profile computes again.
    /// </summary>
    /// <param name="id">
    /// The playlist.
    /// </param>
    /// <param name="excluded">
    /// The new state.
    /// </param>
    /// <returns>
    /// A task that completes with the state written.
    /// </returns>
    public async Task SetExcludedAsync(long id, bool excluded)
    {
        await writer.ExecuteAsync(c => c.Execute("UPDATE playlist SET exclude_from_recs=@on WHERE id=@id", ("@on", excluded), ("@id", id)));
        Notify();
    }

    /// <summary>
    /// Deletes a playlist and retains its metadata, members, cover and pin for undo.
    /// </summary>
    public async Task<LibraryUndo> DeleteAsync(long id, string undoDirectory)
    {
        string? stored = null;
        string? original = null;
        try
        {
            var restore = await writer.ExecuteAsync<Action<SqliteConnection>>(c =>
            {
                var info = c.Query("""
                    SELECT name,name_norm,description,cover_path,created_at,modified_at,kind,source,
                        history_import_id,import_batch,import_origin,source_title,composition_hash,origin_label,exclude_from_recs,rules_json,folder_id,uid
                    FROM playlist WHERE id=@id AND kind IN ('manual','imported','smart')
                    """,
                    r => (Name: r.GetString(0), Norm: r.GetStringOrNull(1), Description: r.GetStringOrNull(2), Cover: r.GetStringOrNull(3),
                        Created: r.GetInt64OrNull(4), Modified: r.GetInt64(5), Kind: r.GetString(6), Source: r.GetStringOrNull(7),
                        ImportId: r.GetInt64OrNull(8), Batch: r.GetStringOrNull(9), Origin: r.GetStringOrNull(10), SourceTitle: r.GetStringOrNull(11),
                        Hash: r.GetStringOrNull(12), OriginLabel: r.GetStringOrNull(13), Excluded: r.GetBoolean(14),
                        Rules: r.GetStringOrNull(15), Folder: r.GetInt64OrNull(16), Uid: r.GetStringOrNull(17)), ("@id", id)).Single();
                var tracks = Items(c, id);
                var pin = PinService.Remove(c, new("playlist", id));
                original = info.Cover;
                if (original != null && File.Exists(original))
                {
                    Directory.CreateDirectory(undoDirectory);
                    stored = Path.Combine(undoDirectory, Guid.NewGuid().ToString("N") + ".jpg");
                    File.Move(original, stored);
                }
                var binding = c.Scalar<long?>("SELECT id FROM transfer_playlist WHERE playlist_id=@id", ("@id", id));
                foreach (var row in tracks)
                    SetRemoved(c, id, row, removed: true);
                c.Execute("DELETE FROM playlist_item WHERE playlist_id=@id; DELETE FROM playlist WHERE id=@id", ("@id", id));
                return db =>
                {
                    db.Execute("""
                        INSERT INTO playlist(id,name,name_norm,description,cover_path,created_at,modified_at,kind,source,
                            history_import_id,import_batch,import_origin,source_title,composition_hash,origin_label,exclude_from_recs,rules_json,folder_id,uid)
                        VALUES(@id,@name,@norm,@description,@cover,@created,@modified,@kind,@source,
                            @import,@batch,@origin,@sourceTitle,@hash,@originLabel,@excluded,@rules,(SELECT id FROM playlist_folder WHERE id=@folder),@uid)
                        """, ("@id", id), ("@name", info.Name), ("@norm", info.Norm), ("@description", info.Description),
                        ("@cover", info.Cover), ("@created", info.Created), ("@modified", info.Modified), ("@kind", info.Kind), ("@source", info.Source),
                        ("@import", info.ImportId), ("@batch", info.Batch), ("@origin", info.Origin), ("@sourceTitle", info.SourceTitle),
                        ("@hash", info.Hash), ("@originLabel", info.OriginLabel), ("@excluded", info.Excluded),
                        ("@rules", info.Rules), ("@folder", info.Folder), ("@uid", info.Uid));
                    if (binding is long transfer)
                        db.Execute("UPDATE transfer_playlist SET playlist_id=@id WHERE id=@binding AND playlist_id IS NULL",
                            ("@id", id), ("@binding", transfer));
                    Rewrite(db, id, tracks);
                    foreach (var row in tracks)
                        SetRemoved(db, id, row, removed: false);
                    if (pin != null) PinService.Restore(db, pin);
                    if (stored != null && original != null) File.Move(stored, original);
                };
            });
            Notify();
            return Undo(restore, () => { if (stored != null) File.Delete(stored); });
        }
        catch
        {
            if (stored != null && File.Exists(stored) && original != null) File.Move(stored, original);
            throw;
        }
    }

    private LibraryUndo Undo(Action<SqliteConnection> restore, Action? discard = null) => new(async () =>
    {
        await writer.ExecuteAsync(restore);
        Notify();
    }, discard);

    private static string Clean(string name) => string.IsNullOrWhiteSpace(name)
        ? throw new ArgumentException("A playlist needs a name.", nameof(name)) : name.Trim();

    internal static List<PlaylistItem> Items(SqliteConnection c, long id) => c.Query(
        "SELECT track_id,pos,added_at,artist,title,album,video_id,entry_id,legacy_batch FROM playlist_item WHERE playlist_id=@id ORDER BY pos",
        r => new PlaylistItem(r.GetInt64OrNull(0) ?? 0, r.GetInt32(1), r.GetInt64OrNull(2), r.IsDBNull(0),
            r.GetStringOrNull(3), r.GetStringOrNull(4), r.GetStringOrNull(5), r.GetStringOrNull(6))
        { EntryId = r.GetInt64(7), LegacyBatch = r.GetStringOrNull(8) }, ("@id", id));

    internal static void Rewrite(SqliteConnection c, long id, IEnumerable<PlaylistItem> rows)
    {
        c.Execute("DELETE FROM playlist_item WHERE playlist_id=@id", ("@id", id));
        var index = 0;
        foreach (var row in rows)
            c.Execute("""
                INSERT INTO playlist_item(entry_id,playlist_id,pos,track_id,added_at,artist,title,album,video_id,legacy_batch)
                VALUES(@entry,@id,@pos,@track,@added,@artist,@title,@album,@video,@batch)
                """, ("@entry", row.EntryId), ("@id", id), ("@pos", index++), ("@track", row.Missing ? null : row.Track),
                ("@added", row.Added), ("@artist", row.Artist), ("@title", row.Title), ("@album", row.Album), ("@video", row.VideoId),
                ("@batch", row.LegacyBatch));
    }

    internal static void SetRemoved(SqliteConnection c, long playlist, PlaylistItem row, bool removed)
    {
        if (removed && row.LegacyBatch is not null)
        {
            var source = c.Scalar<string>("SELECT import_origin FROM playlist WHERE id=@id", ("@id", playlist));
            if (source is not null)
            {
                var old = Sources.Imports.TransferPlaylists.Load(c, source).FirstOrDefault(binding => binding.Id == -playlist);
                if (old is not null)
                    Sources.Imports.TransferPlaylists.Bind(c, old, source, new(old.Title, []), row.LegacyBatch);
            }
        }
        c.Execute("""
            UPDATE transfer_entry SET state=@state WHERE entry_id=@entry AND state=@previous
            """, ("@entry", row.EntryId), ("@state", removed ? "removed_by_owner" : "applied"),
            ("@previous", removed ? "applied" : "removed_by_owner"));
    }

    private void Touch(SqliteConnection c, long id) => c.Execute("UPDATE playlist SET modified_at=@now WHERE id=@id", ("@id", id), ("@now", Now));

    internal void Notify()
    {
        resume?.NotifyChanged();
        Changed?.Invoke();
    }
}
