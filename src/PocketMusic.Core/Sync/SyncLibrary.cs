using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;
using PocketMusic.Core.DataSafety.Publishing;
using PocketMusic.Core.Library;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Library.Favorites;
using PocketMusic.Core.Library.Import;
using PocketMusic.Core.Library.State;
using PocketMusic.Core.Library.Tags;
using PocketMusic.Core.Library.Ui;
using PocketMusic.Core.Lyrics;
using PocketMusic.Core.Metadata.Enrichment;
using PocketMusic.Core.Platform;
using PocketMusic.Core.Recommendations.Control;
using PocketMusic.Core.Recommendations.Signals;
using PocketMusic.Core.Sources.Imports;
using PocketMusic.Core.Text;

namespace PocketMusic.Core.Sync;

/// <summary>
/// A playlist that was deleted here because it was deleted on the other device.
/// </summary>
/// <param name="Uid">
/// Its lasting id.
/// </param>
/// <param name="Name">
/// Its name.
/// </param>
public sealed record RemovedPlaylist(string Uid, string Name);

/// <summary>
/// The library as the sync sees it: tells what is in it, gives its files and takes in what the other device has. Files come in through the
/// publisher and go only to the trash, so nothing here writes or deletes a file of the collection by itself.
/// </summary>
public sealed partial class SyncLibrary(LibraryDbWriter writer, IPublishRequests publisher, ILibraryCommands commands, OwnerTagEditor tags, TasteReactions reactions,
    FavoritesService favorites, PlaylistService playlists, AlbumCoverPublisher covers, IPublishFileSystem files, IStorageAccess storage, IAppDirectories directories,
    LibraryEvents events, TimeProvider time, ILogger<SyncLibrary> logger)
{
    private const string Surface = "unknown";

    // How many files of the library are looked at before the folder counts as the right one.
    private const int Probes = 20;

    // How long a playlist the other device deleted can be brought back, like a track in the trash.
    private static readonly TimeSpan RemovedLife = TimeSpan.FromDays(30);

    private string Folder => Path.Combine(directories.StagingDirectory, "sync");

    internal TimeProvider Time => time;

    /// <summary>
    /// Whether the music folder is there with the files the library knows: an empty mount point is not a library without music.
    /// </summary>
    /// <returns>
    /// Whether the sync may compare the library.
    /// </returns>
    internal async Task<bool> IsFolderThereAsync()
    {
        await writer.Ready.ConfigureAwait(false);
        if (!storage.HasCollectionAccess || !storage.IsMounted)
            return false;
        var known = await writer.Database.ReadAsync(c => c.Query(
            "SELECT path FROM file WHERE publish_state = 'published' ORDER BY id DESC LIMIT @n", r => r.GetString(0), ("@n", Probes))).ConfigureAwait(false);
        try
        {
            return known.Count == 0 ? files.DirectoryExists(storage.CollectionRoot) : known.Any(files.FileExists);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>
    /// What this library remembers of a device: the last finished syncs, the latest first, and the difference of the clocks then.
    /// </summary>
    internal sealed record Memory(string[] Finished, long? Clock);

    /// <summary>
    /// Reads what is remembered of a device.
    /// </summary>
    /// <param name="peer">
    /// The ID of the device.
    /// </param>
    /// <returns>
    /// The memory.
    /// </returns>
    internal Task<Memory> RememberAsync(string peer) => writer.Database.ReadAsync(c =>
        c.Query("SELECT last_id, before_id, clock FROM sync_peer WHERE id = @p",
            r => new Memory([.. new[] { r.GetStringOrNull(0), r.GetStringOrNull(1) }.OfType<string>()], r.GetInt64OrNull(2)), ("@p", peer)).FirstOrDefault() ?? new([], null));

    /// <summary>
    /// When a device was last synced with.
    /// </summary>
    /// <returns>
    /// The times by the ID of the device.
    /// </returns>
    internal async Task<Dictionary<string, DateTimeOffset>> TimesAsync()
    {
        await writer.Ready.ConfigureAwait(false);
        return await writer.Database.ReadAsync(c => c.Query("SELECT id, last_at FROM sync_peer WHERE last_at IS NOT NULL",
            r => (Id: r.GetString(0), At: DateTimeOffset.FromUnixTimeMilliseconds(r.GetInt64(1)))).ToDictionary(p => p.Id, p => p.At)).ConfigureAwait(false);
    }

    /// <summary>
    /// Two things that are one, by their uids. The file is the own one both sides have seen.
    /// </summary>
    internal sealed record Pair(string Kind, string Uid, string There, string? File = null, bool Whole = false);

    /// <summary>
    /// Writes down that a sync is over on this side, together with what belongs together from now on.
    /// </summary>
    /// <param name="peer">
    /// The ID of the device.
    /// </param>
    /// <param name="sync">
    /// The ID of the sync.
    /// </param>
    /// <param name="common">
    /// The sync both had in common when it began: it stays, because the other side may not hear that this one is over.
    /// </param>
    /// <param name="top">
    /// The number of the last change the list of this sync told about.
    /// </param>
    /// <param name="clock">
    /// The clock of the host minus the clock of the guest.
    /// </param>
    /// <param name="pairs">
    /// The tracks and playlists both have.
    /// </param>
    /// <param name="left">
    /// What it left undone.
    /// </param>
    /// <returns>
    /// A task that ends when it is written.
    /// </returns>
    internal async Task FinishAsync(string peer, string sync, string? common, long top, long clock, IReadOnlyList<Pair> pairs, Unfinished left)
    {
        var pictures = await writer.ExecuteAsync(c =>
        {
            c.Execute(
                """
                INSERT INTO sync_peer (id, last_id, last_seq, last_at, clock, unfinished) VALUES (@p, @s, @top, @now, @clock, @left)
                ON CONFLICT (id) DO UPDATE SET before_seq = CASE @common WHEN last_id THEN last_seq WHEN before_id THEN before_seq ELSE 0 END, before_id = @common,
                    last_id = excluded.last_id, last_seq = excluded.last_seq, last_at = excluded.last_at, clock = excluded.clock, unfinished = excluded.unfinished
                """, ("@p", peer), ("@s", sync), ("@common", common), ("@top", top), ("@now", Now), ("@clock", clock), ("@left", (int)left));
            var known = PairsOf(c, peer);
            foreach (var pair in pairs)
            {
                if (!known.TryGetValue((pair.Kind, pair.Uid), out var former) || former != pair)
                    Remember(c, peer, pair);
            }

            var old = Now - (long)RemovedLife.TotalMilliseconds;
            var covers = c.Query("SELECT cover_path FROM sync_removed WHERE removed_at < @t AND cover_path IS NOT NULL", r => r.GetString(0), ("@t", old));
            c.Execute("DELETE FROM sync_removed WHERE removed_at < @t", ("@t", old));
            return covers.Where(path => !IsPictureUsed(c, path)).ToList();
        }).ConfigureAwait(false);
        pictures.ForEach(DeletePicture);
    }

    /// <summary>
    /// What a sync that came to its end has left undone here.
    /// </summary>
    internal enum Unfinished
    {
        /// <summary>
        /// Nothing.
        /// </summary>
        None = 0,

        /// <summary>
        /// Something could not be written, for want of space for example.
        /// </summary>
        Failed = 1,

        /// <summary>
        /// Files stayed away because this device copies no music.
        /// </summary>
        NoMusic = 2,
    }

    private static Dictionary<(string Kind, string Uid), Pair> PairsOf(SqliteConnection c, string peer) => c.Query(
        "SELECT kind, uid, there, file, whole FROM sync_pair WHERE peer = @p", r => new Pair(r.GetString(0), r.GetString(1), r.GetString(2), r.GetStringOrNull(3), r.GetBoolean(4)),
        ("@p", peer)).ToDictionary(pair => (pair.Kind, pair.Uid));

    // Several tracks here may be one track there. One that is gone has no part in it any more.
    private static void Remember(SqliteConnection c, string peer, Pair pair)
    {
        c.Execute(
            """
            INSERT INTO sync_pair (peer, kind, uid, there, file, whole) VALUES (@p, @k, @u, @t, @f, @w)
            ON CONFLICT (peer, kind, uid) DO UPDATE SET there = excluded.there, file = excluded.file, whole = excluded.whole
            """, ("@p", peer), ("@k", pair.Kind), ("@u", pair.Uid), ("@t", pair.There), ("@f", pair.File), ("@w", pair.Whole));
        c.Execute(
            """
            DELETE FROM sync_pair WHERE peer = @p AND kind = @k AND there = @t AND uid <> @u
                AND (kind = 'playlist' OR uid NOT IN (SELECT uid FROM track WHERE uid IS NOT NULL AND state = 'active'))
            """, ("@p", peer), ("@k", pair.Kind), ("@t", pair.There), ("@u", pair.Uid));
    }

    /// <summary>
    /// Forgets the syncs with a device and what it had sent of files that are not whole yet.
    /// </summary>
    /// <param name="peer">
    /// The ID of the device.
    /// </param>
    /// <returns>
    /// A task that ends when it is written.
    /// </returns>
    internal async Task ForgetAsync(string peer)
    {
        await writer.Ready.ConfigureAwait(false);
        await writer.ExecuteAsync(c => { c.Execute("DELETE FROM sync_peer WHERE id = @p; DELETE FROM sync_pair WHERE peer = @p; DELETE FROM sync_waiting WHERE peer = @p; DELETE FROM sync_heard WHERE peer = @p", ("@p", peer)); }).ConfigureAwait(false);
        await CleanAsync(peer).ConfigureAwait(false);
    }

    private long Now => time.GetUtcNow().ToUnixTimeMilliseconds();

    private sealed record Change(long Seq, long At, bool Gone, string? Origin, string? Files, string? Sounds);

    /// <summary>
    /// Reads what this library tells the other device.
    /// </summary>
    /// <param name="peer">
    /// The ID of the other device.
    /// </param>
    /// <param name="common">
    /// The last sync both have finished, or <c>null</c>.
    /// </param>
    /// <param name="token">
    /// Stops the reading.
    /// </param>
    /// <returns>
    /// The list, and the number of the last change it tells about.
    /// </returns>
    internal async Task<(SyncList List, long Top)> ReadAsync(string peer, string? common, CancellationToken token)
    {
        await FinishWordsAsync().ConfigureAwait(false);
        // Nothing known already was decided later than now: such a time is from a clock that was wrong, and would beat every decision to come.
        await writer.ExecuteAsync(c => c.Execute("UPDATE sync_change SET at = @now WHERE at > @now + 60000", ("@now", Now)), token).ConfigureAwait(false);
        var (list, top, unknown) = await writer.Database.ReadAsync(c => Read(c, peer, common), token).ConfigureAwait(false);
        // A file is hashed by the scan some time after it is found; here its hash is needed now.
        foreach (var (index, path, known, isMain) in unknown)
        {
            token.ThrowIfCancellationRequested();
            var track = list.Tracks[index];
            var hash = await HashAsync(path).ConfigureAwait(false);
            if (!isMain)
            {
                if (hash is not null && !track.Files.Contains(hash))
                    list.Tracks[index] = track with { Files = [.. track.Files, hash] };
                continue;
            }

            list.Tracks[index] = hash is null ? track with { Available = false } : track with { Files = [hash, .. track.Files], Same = hash == known };
        }

        return (list, top);
    }

    private Task<string?> HashAsync(string path) => Task.Run(() =>
    {
        try
        {
            return files.ComputeSha256(path);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    });

    private static (SyncList List, long Top, List<(int Index, string Path, string? Known, bool IsMain)> Unknown) Read(SqliteConnection c, string peer, string? common)
    {
        // First of all: what changes during the reading belongs to the next sync.
        var top = c.Scalar<long>("SELECT seq FROM sqlite_sequence WHERE name = 'sync_change'");
        var since = common is null ? 0 : c.Scalar<long>(
            "SELECT CASE @s WHEN last_id THEN last_seq WHEN before_id THEN before_seq END FROM sync_peer WHERE id = @p", ("@s", common), ("@p", peer));
        var changes = c.Query("SELECT kind, key, seq, at, gone, origin, files, sounds FROM sync_change",
            r => (Kind: r.GetString(0), Key: r.GetString(1), Change: new Change(r.GetInt64(2), r.GetInt64(3), r.GetBoolean(4), r.GetStringOrNull(5), r.GetStringOrNull(6),
                r.GetStringOrNull(7)))).ToDictionary(row => (row.Kind, row.Key), row => row.Change);
        Change? Of(string kind, object key) => changes.GetValueOrDefault((kind, Convert.ToString(key, CultureInfo.InvariantCulture)!));
        bool IsNew(Change? change) => common is null || change is not null && change.Seq > since && change.Origin != peer;

        var liked = c.Query("SELECT target_type, kind, target_id, created_at_utc FROM feedback WHERE kind IN ('like', 'never')",
            r => (Type: r.GetString(0), Kind: r.GetString(1), Id: r.GetInt64(2), At: r.GetInt64(3))).ToDictionary(row => (row.Type, row.Kind, row.Id), row => row.At);
        SyncFlag? Flag(string kind, long recording)
        {
            var change = Of("feedback", $"recording:{kind}:{recording}");
            var on = liked.TryGetValue(("recording", kind, recording), out var at);
            return on || change is { Gone: true } ? new(on ? 1 : 0, change?.At ?? at, IsNew(change)) : null;
        }

        var thumbs = TasteReactions.Thumbs(c);
        SyncFlag? Thumb(long track)
        {
            var change = Of("thumb", track);
            var on = thumbs.TryGetValue(track, out var thumb);
            return on || change is { Gone: true } ? new(on ? thumb.Up ? 1 : -1 : 0, change?.At ?? thumb.At, IsNew(change)) : null;
        }

        var pairs = PairsOf(c, peer);
        var copies = c.Query(
            """
            SELECT tf.track_id, f.id, f.sha256, f.size, f.publish_state = 'published', f.artwork_id IS NULL AND coalesce(f.folder_artwork_id, a.id) IS NOT NULL, f.path, s.sound, f.duration_ms
            FROM track_file tf JOIN file f ON f.id = tf.file_id LEFT JOIN sync_sound s ON s.file_id = f.id AND s.sha256 = f.sha256
            LEFT JOIN track t ON t.id = tf.track_id LEFT JOIN release r ON r.id = t.release_id LEFT JOIN artwork a ON a.id = r.artwork_id AND a.source_kind = 'folder'
            ORDER BY tf.track_id, f.publish_state = 'published' DESC, tf.is_primary DESC, f.id
            """,
            r => (Track: r.GetInt64(0), File: r.GetInt64(1), Hash: r.GetStringOrNull(2), Size: r.GetInt64(3), There: r.GetBoolean(4), Cover: r.GetBoolean(5),
                Path: r.GetString(6), Sound: r.GetStringOrNull(7), Length: r.GetInt64OrNull(8))).ToLookup(f => f.Track);
        var list = new SyncList();
        var unknown = new List<(int, string, string?, bool)>();
        var rows = c.Query(
            """
            SELECT t.id, t.state, t.recording_id, coalesce(t.title_override, rec.title), t.title_norm, rec.mbid, ar.name, ar.name_norm, ar.kind, r.title, r.title_norm,
                aa.name, t.disc_no, t.track_no, t.added_at, t.trashed_at, t.hidden_at IS NOT NULL OR r.hidden_at IS NOT NULL, t.uid, ar.mbid
            FROM track t JOIN recording rec ON rec.id = t.recording_id
            LEFT JOIN release r ON r.id = t.release_id
            LEFT JOIN artist aa ON aa.id = r.album_artist_id
            LEFT JOIN artist ar ON ar.id = (SELECT ra.artist_id FROM recording_credit ra WHERE ra.recording_id = rec.id AND ra.role = 'primary' ORDER BY ra.position LIMIT 1)
            ORDER BY t.id
            """,
            r => (Id: r.GetInt64(0), State: r.GetString(1), Recording: r.GetInt64(2), Title: r.GetString(3), TitleNorm: r.GetString(4), Mbid: r.GetStringOrNull(5),
                Artist: r.GetStringOrNull(8) == "unknown" ? null : r.GetStringOrNull(6), ArtistNorm: r.GetStringOrNull(7), Album: r.GetStringOrNull(9),
                AlbumNorm: r.GetStringOrNull(10), AlbumArtist: r.GetStringOrNull(11), Disc: r.GetInt32OrNull(12), Number: r.GetInt32OrNull(13), Added: r.GetInt64(14),
                Trashed: r.GetInt64OrNull(15), Hidden: r.GetBoolean(16), Uid: r.GetString(17), ArtistMbid: r.GetStringOrNull(18)));
        foreach (var row in rows)
        {
            var pair = pairs.GetValueOrDefault((SyncChanges.Track, row.Uid));
            if (row.Hidden)
            {
                if (pair is not null)
                    list.Hidden.Add(new(row.Uid, pair.There));
                continue;
            }

            var change = Of("track", row.Id);
            var place = row.State switch { "active" => SyncPlace.Library, "trashed" => SyncPlace.Trash, _ => SyncPlace.Gone };
            if (place == SyncPlace.Gone)
            {
                if (change is not null)
                    list.Tracks.Add(new(row.Id, row.Uid, Words(change.Files), new(null, null, null, null))
                    {
                        Place = place, There = pair?.There, Sounds = Words(change.Sounds), At = change.At, Changed = IsNew(change),
                    });
                continue;
            }

            var own = copies[row.Id].ToList();
            var main = own.FirstOrDefault();
            // The number of the disc is often missing where there is one.
            var key = row.ArtistNorm is null ? null : string.Join('\n', row.TitleNorm, row.ArtistNorm, row.AlbumNorm,
                row.AlbumNorm is null ? null : $"{row.Disc ?? 1}/{row.Number}");
            var edit = own.Select(f => Of("tags", f.File)).OfType<Change>().MaxBy(e => e.Seq);
            // The main one last, so that its hash comes to stand first.
            unknown.AddRange(own.Skip(1).Prepend(main).Reverse().Where(f => f.There && f.Hash is null).Select(f => (list.Tracks.Count, f.Path, pair?.File, f.File == main.File)));
            list.Tracks.Add(new(row.Id, row.Uid, [.. own.Select(f => f.Hash).OfType<string>().Distinct()], new(row.Title, row.Artist, row.Album, row.AlbumArtist))
            {
                Place = place, There = pair?.There, Same = main.Hash is not null && main.Hash == pair?.File, Whole = pair?.Whole == true,
                Key = key is null ? null : Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(key)))[..32], Mbid = row.Mbid, Artist = row.ArtistMbid,
                Length = main.Length ?? 0, Number = row.Number, Available = main.There, Size = main.Size, Cover = main is { There: true, Cover: true },
                At = change?.At ?? (place == SyncPlace.Library ? row.Added : row.Trashed ?? row.Added), Changed = IsNew(change),
                Like = Flag("like", row.Recording), Never = Flag("never", row.Recording), Thumb = Thumb(row.Id),
                Sounds = [.. own.Select(f => f.Sound).OfType<string>().Distinct()], EditedAt = edit?.At ?? 0, EditChanged = edit is not null && IsNew(edit),
            });
        }

        ReadMarks(c, list, liked, changes, IsNew);
        ReadPlaylists(c, list, changes, pairs, IsNew);
        return (list, top, unknown);
    }

    private static string[] Words(string? text) => text?.Split(' ', StringSplitOptions.RemoveEmptyEntries) ?? [];

    // An excluded artist may be one the library does not have; the number of such one is negative.
    private const string MarkNames =
        """
        SELECT 'artist', id, name, NULL, mbid FROM artist WHERE kind = 'normal'
        UNION ALL SELECT 'artist', -num, name, NULL, mbid FROM network_artist
        UNION ALL SELECT 'release_group', g.id, g.title, a.name, g.mbid FROM release_group g LEFT JOIN artist a ON a.id = g.artist_id
        UNION ALL SELECT 'style', id, name, NULL, NULL FROM style
        """;

    private static void ReadMarks(SqliteConnection c, SyncList list, Dictionary<(string Type, string Kind, long Id), long> on,
        Dictionary<(string Kind, string Key), Change> changes, Func<Change?, bool> isNew)
    {
        var wanted = on.Keys.Where(k => k.Type != "recording").Concat(changes.Keys.Where(k => k.Kind == "feedback").Select(k => k.Key.Split(':'))
            .Where(k => k.Length == 3 && k[0] != "recording").Select(k => (Type: k[0], Kind: k[1], Id: long.Parse(k[2], CultureInfo.InvariantCulture)))).ToHashSet();
        if (wanted.Count == 0)
            return;
        var names = c.Query(MarkNames, r => (Type: r.GetString(0), Id: r.GetInt64(1), Name: r.GetString(2), Artist: r.GetStringOrNull(3), Mbid: r.GetStringOrNull(4)))
            .ToLookup(n => (n.Type, n.Id));
        foreach (var key in wanted.Order())
        {
            // Without its row nobody knows any more what was marked.
            if (names[(key.Type, key.Id)].Select(n => ((string, long, string Name, string? Artist, string? Mbid)?)n).FirstOrDefault() is not { } name)
                continue;
            var change = changes.GetValueOrDefault(("feedback", $"{key.Type}:{key.Kind}:{key.Id}"));
            var stands = on.TryGetValue(key, out var at);
            list.Marks.Add(new(key.Type, key.Kind, name.Name, name.Artist, name.Mbid, stands, change?.At ?? at, isNew(change)));
        }
    }

    private static void ReadPlaylists(SqliteConnection c, SyncList list, Dictionary<(string Kind, string Key), Change> changes, Dictionary<(string Kind, string Uid), Pair> pairs,
        Func<Change?, bool> isNew)
    {
        var items = c.Query(
            """
            SELECT i.playlist_id, i.track_id FROM playlist_item i JOIN track t ON t.id = i.track_id AND t.state <> 'deleted'
            JOIN playlist p ON p.id = i.playlist_id AND p.kind IN ('manual', 'imported') ORDER BY i.playlist_id, i.pos
            """, r => (Playlist: r.GetInt64(0), Track: r.GetInt64(1))).ToLookup(i => i.Playlist, i => i.Track);
        var uids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var row in c.Query("SELECT id, uid, name, nullif(description, ''), modified_at, kind FROM playlist WHERE uid IS NOT NULL ORDER BY id",
            r => (Id: r.GetInt64(0), Uid: r.GetString(1), Name: r.GetString(2), Description: r.GetStringOrNull(3), At: r.GetInt64(4), Kind: r.GetString(5))))
        {
            uids.Add(row.Uid);
            // The rules of a smart playlist name playlists of this device by number, so it stays here.
            if (row.Kind is not ("manual" or "imported"))
                continue;
            var change = changes.GetValueOrDefault(("playlist", row.Uid));
            list.Playlists.Add(new(row.Uid, row.Name, row.Description, [.. items[row.Id]], change?.At ?? row.At, isNew(change))
            {
                There = pairs.GetValueOrDefault((SyncChanges.Playlist, row.Uid))?.There,
            });
        }

        foreach (var ((kind, uid), change) in changes)
        {
            if (kind == "playlist" && change.Gone && !uids.Contains(uid))
                list.Playlists.Add(new(uid, "", null, [], change.At, isNew(change)) { Gone = true, There = pairs.GetValueOrDefault((SyncChanges.Playlist, uid))?.There });
        }
    }

    /// <summary>
    /// Hashes the audio of tracks without their tags. What was hashed before is remembered while the file is the same.
    /// </summary>
    /// <param name="tracks">
    /// The numbers of the tracks.
    /// </param>
    /// <param name="progress">
    /// Hears how many are done.
    /// </param>
    /// <param name="token">
    /// Stops the work.
    /// </param>
    /// <returns>
    /// The hashes by the track; a track of a format that cannot be read this way is not among them.
    /// </returns>
    internal async Task<Dictionary<long, string>> SoundsAsync(IReadOnlyList<long> tracks, Action<int>? progress, CancellationToken token)
    {
        var sounds = new Dictionary<long, string>();
        var done = 0;
        foreach (var chunk in tracks.Chunk(200))
        {
            var (ids, parameters) = Sql.InList(chunk);
            var rows = await writer.Database.ReadAsync(c => c.Query(
                $"""
                SELECT p.track_id, p.file_id, p.path, f.sha256, s.sound, s.file_id IS NOT NULL FROM v_track_playable_file p JOIN file f ON f.id = p.file_id
                LEFT JOIN sync_sound s ON s.file_id = f.id AND s.sha256 = f.sha256 WHERE p.track_id IN {ids}
                """,
                r => (Track: r.GetInt64(0), File: r.GetInt64(1), Path: r.GetString(2), Hash: r.GetStringOrNull(3), Sound: r.GetStringOrNull(4),
                    Known: r.GetBoolean(5)), parameters), token).ConfigureAwait(false);
            var read = new List<(long File, string Hash, string? Sound)>();
            foreach (var row in rows)
            {
                token.ThrowIfCancellationRequested();
                var sound = row.Known ? row.Sound : await Task.Run(() => SoundOf(row.Path), token).ConfigureAwait(false);
                if (sound is not null)
                    sounds[row.Track] = sound;
                if (row is { Known: false, Hash: { } hash })
                    read.Add((row.File, hash, sound));
                progress?.Invoke(++done);
            }

            if (read.Count > 0)
            {
                await writer.ExecuteAsync(c =>
                {
                    foreach (var (file, hash, sound) in read)
                    {
                        c.Execute("INSERT OR REPLACE INTO sync_sound (file_id, sha256, sound) SELECT id, @h, @s FROM file WHERE id = @f",
                            ("@f", file), ("@h", hash), ("@s", sound));
                    }
                }, token).ConfigureAwait(false);
            }
        }

        return sounds;
    }

    private string? SoundOf(string path)
    {
        try
        {
            var kind = ContainerSniffer.Sniff(path, files.OpenRead).Container;
            using var stream = files.OpenRead(path);
            return AudioContent.Read(stream, kind)?.Sound;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>
    /// Opens a file for the other device. Only the number of a track is asked for, so no other file can be reached.
    /// </summary>
    /// <param name="want">
    /// What is asked for.
    /// </param>
    /// <returns>
    /// The description, and the stream at the asked place; the stream is <c>null</c> when there is no such file.
    /// </returns>
    internal async Task<(SyncFile File, Stream? Body)> OpenAsync(SyncWant want)
    {
        var none = new SyncFile(-1, null, null, null, null);
        var row = await writer.Database.ReadAsync(c => c.Query(
            """
            SELECT p.path, f.sha256, l.plain, l.synced_lrc, l.source, coalesce(a.source_path, own.source_path) FROM v_track_playable_file p JOIN file f ON f.id = p.file_id
            JOIN track t ON t.id = p.track_id AND t.state = 'active'
            LEFT JOIN lyrics l ON l.recording_id = t.recording_id AND l.outcome IN ('synced', 'plain') AND l.source <> 'tag'
            LEFT JOIN artwork a ON a.id = f.folder_artwork_id AND a.source_kind = 'folder'
            LEFT JOIN release r ON r.id = t.release_id LEFT JOIN artwork own ON own.id = r.artwork_id AND own.source_kind = 'folder' WHERE p.track_id = @t
            """,
            r => (Path: r.GetString(0), Hash: r.GetStringOrNull(1), Plain: r.GetStringOrNull(2), Synced: r.GetStringOrNull(3), Source: r.GetStringOrNull(4),
                Cover: r.GetStringOrNull(5)), ("@t", want.Track)).FirstOrDefault()).ConfigureAwait(false);
        var path = want.Cover ? row.Cover : row.Path;
        // The cover of a downloaded album may lie in the folder of the app alone.
        if (path is null || !CollectionPaths.IsInside(path, storage.LibraryRoot) && !(want.Cover && CollectionPaths.IsInside(path, covers.AssetFolder)))
            return (none, null);
        try
        {
            var stream = files.OpenRead(path);
            if (want.From > stream.Length)
            {
                await stream.DisposeAsync().ConfigureAwait(false);
                return (none, null);
            }

            stream.Position = want.From;
            return (want.Cover ? new(stream.Length, null, null, null, null) : new(stream.Length, row.Hash, row.Plain, row.Synced, row.Source), stream);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            logger.LogInformation($"A file for the other device could not be opened ({exception.GetType().Name}).");
            return (none, null);
        }
    }
}
