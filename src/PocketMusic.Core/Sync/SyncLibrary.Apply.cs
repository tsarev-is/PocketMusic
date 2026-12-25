using System.Globalization;
using System.Security.Cryptography;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;
using PocketMusic.Core.DataSafety.Publishing;
using PocketMusic.Core.Library;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Library.Favorites;
using PocketMusic.Core.Library.Import;
using PocketMusic.Core.Library.Tags;
using PocketMusic.Core.Library.Ui;
using PocketMusic.Core.Lyrics;
using PocketMusic.Core.Metadata.Enrichment;
using PocketMusic.Core.Recommendations.Control;
using PocketMusic.Core.Recommendations.Signals;
using PocketMusic.Core.Sources.Imports;
using PocketMusic.Core.Text;

namespace PocketMusic.Core.Sync;

public sealed partial class SyncLibrary
{
    // What stays free for the database and the rest of the phone.
    private const long Reserve = 100L * 1024 * 1024;

    // Two answers about the free space of one volume differ by what was written between them.
    private const long SameVolume = 16L * 1024 * 1024;

    private string FolderOf(string peer) => Path.Combine(Folder, peer);

    /// <summary>
    /// The place a file of the other device is received in. The name is the hash, so a broken sync finds what it already has, and every device has
    /// its own folder, so a sync with another one leaves it alone.
    /// </summary>
    /// <param name="peer">
    /// The ID of the other device.
    /// </param>
    /// <param name="track">
    /// The track of the other device.
    /// </param>
    /// <returns>
    /// The path.
    /// </returns>
    internal string PartOf(string peer, SyncTrack track) => Path.Combine(FolderOf(peer), track.Files[0], "track.part");

    /// <summary>
    /// How much of a file is here from a sync that broke off.
    /// </summary>
    /// <param name="peer">
    /// The ID of the other device.
    /// </param>
    /// <param name="track">
    /// The track of the other device.
    /// </param>
    /// <returns>
    /// The number of bytes.
    /// </returns>
    internal long Received(string peer, SyncTrack track)
    {
        var part = new FileInfo(PartOf(peer, track));
        if (!part.Exists)
            return 0;
        if (part.Length <= track.Size)
            return part.Length;
        part.Delete();
        return 0;
    }

    /// <summary>
    /// Whether a file fits, both where it is received and in the collection.
    /// </summary>
    /// <param name="peer">
    /// The ID of the other device.
    /// </param>
    /// <param name="track">
    /// The track of the other device.
    /// </param>
    /// <returns>
    /// Whether there is room.
    /// </returns>
    internal bool HasRoom(string peer, SyncTrack track)
    {
        Directory.CreateDirectory(FolderOf(peer));
        var left = track.Size - Received(peer, track);
        var (here, there) = (files.GetFreeSpace(Folder), files.GetFreeSpace(storage.LibraryRoot));
        return Math.Abs(here - there) < SameVolume
            ? Math.Min(here, there) >= left + track.Size + Reserve
            : here >= left + Reserve && there >= track.Size + Reserve;
    }

    /// <summary>
    /// Whether a track that would be copied is one the owner hid here. It is remembered as that one, so the next sync leaves both alone.
    /// </summary>
    /// <param name="peer">
    /// The ID of the other device.
    /// </param>
    /// <param name="track">
    /// The track of the other device.
    /// </param>
    /// <param name="sound">
    /// The hash of its audio, once the file is here.
    /// </param>
    /// <param name="token">
    /// Stops the look.
    /// </param>
    /// <returns>
    /// Whether it is not to be copied.
    /// </returns>
    internal Task<bool> IsHiddenAsync(string peer, SyncTrack track, string? sound, CancellationToken token) => writer.ExecuteAsync(c =>
    {
        var (list, parameters) = Sql.InList(track.Files);
        var hidden = c.Query(
            $"""
            SELECT t.uid, f.sha256 FROM track t LEFT JOIN release r ON r.id = t.release_id
            LEFT JOIN file f ON f.id = (SELECT tf.file_id FROM track_file tf WHERE tf.track_id = t.id ORDER BY tf.is_primary DESC LIMIT 1)
            WHERE (t.hidden_at IS NOT NULL OR r.hidden_at IS NOT NULL) AND (t.uid = @u
                OR t.id IN (SELECT tf.track_id FROM track_file tf JOIN file f ON f.id = tf.file_id WHERE f.sha256 IN {list})
                OR t.id IN (SELECT tf.track_id FROM track_file tf JOIN file f ON f.id = tf.file_id JOIN sync_sound s ON s.file_id = f.id AND s.sha256 = f.sha256 WHERE s.sound = @s)) LIMIT 1
            """, r => new Pair(SyncChanges.Track, r.GetString(0), track.Uid, r.GetStringOrNull(1) is { } hash && (sound is not null || track.Files.Contains(hash)) ? hash : null), [.. parameters, ("@u", track.Uid), ("@s", sound)]).FirstOrDefault();
        if (hidden is not null)
            Remember(c, peer, hidden);
        return hidden is not null;
    }, token);

    // The same song may have other tags there.
    private async Task<bool> IsHiddenSoundAsync(string peer, SyncTrack track, string part, CancellationToken token)
    {
        var hidden = await writer.Database.ReadAsync(c => c.Query(
            "SELECT t.id FROM track t LEFT JOIN release r ON r.id = t.release_id WHERE t.state = 'active' AND (t.hidden_at IS NOT NULL OR r.hidden_at IS NOT NULL)",
            r => r.GetInt64(0)), token).ConfigureAwait(false);
        if (hidden.Count == 0 || await Task.Run(() => SoundOf(part), token).ConfigureAwait(false) is not { } sound)
            return false;
        // They are read once and remembered.
        await SoundsAsync(hidden, null, token).ConfigureAwait(false);
        return await IsHiddenAsync(peer, track, sound, token).ConfigureAwait(false);
    }

    /// <summary>
    /// Checks a received file and gives it to the publisher, which chooses its place by the tags. The plan has already found that the track is not
    /// in the library, so it becomes one of its own, also beside another song of the same names.
    /// </summary>
    /// <param name="copy">
    /// What was asked for.
    /// </param>
    /// <param name="file">
    /// What the other device said about the file.
    /// </param>
    /// <param name="peer">
    /// The ID of the other device.
    /// </param>
    /// <param name="shift">
    /// What to take from a time of the plan to get the clock of this device.
    /// </param>
    /// <param name="token">
    /// Stops the work.
    /// </param>
    /// <returns>
    /// The track of this library, or <c>null</c> when the file was refused, whether the storage is full, and whether the owner hid this song here.
    /// </returns>
    internal async Task<(Taken? Track, bool NoSpace, bool IsHidden)> TakeAsync(TrackCopy copy, SyncFile file, string peer, long shift, CancellationToken token)
    {
        var (track, at) = (copy.Track, copy.At - shift);
        var part = PartOf(peer, track);
        var (hash, sniff) = await Task.Run(() => (HashOf(part), ContainerSniffer.Sniff(part, File.OpenRead)), token).ConfigureAwait(false);
        if (hash != track.Files[0] || sniff is not { Status: SniffStatus.Supported, Container: { } container })
        {
            // A file that changed while it was sent, or no music at all: the next sync begins it anew.
            Discard(peer, track);
            return (null, false, false);
        }

        if (copy.Into == 0 && await IsHiddenSoundAsync(peer, track, part, token).ConfigureAwait(false))
        {
            Discard(peer, track);
            return (null, false, true);
        }

        var ready = Path.ChangeExtension(part, container switch
        {
            ContainerKind.Mp3 => ".mp3",
            ContainerKind.Mp4 => ".m4a",
            ContainerKind.Flac => ".flac",
            ContainerKind.WebM => ".webm",
            _ => ".ogg",
        });
        File.Move(part, ready, overwrite: true);
        var (last, lost) = await writer.Database.ReadAsync(c => (c.Scalar<long>("SELECT coalesce(max(id), 0) FROM track"), copy.Into == 0 ? null : c.Scalar<long?>(
            "SELECT f.id FROM track_file tf JOIN file f ON f.id = tf.file_id WHERE tf.track_id = @t AND f.publish_state = 'missing' ORDER BY tf.is_primary DESC LIMIT 1",
            ("@t", copy.Into))), token).ConfigureAwait(false);
        var hints = new TagHints(track.Tags.Title, track.Tags.Artist, track.Tags.Album, track.Number, AlbumArtist: track.Tags.AlbumArtist);
        var result = await publisher.PublishAsync(new(PublishKind.Copy, ready, Staging: true, Hints: hints) { IntoFileId = lost, IsOwnTrack = true }, token).ConfigureAwait(false);
        if (!result.IsSuccess)
        {
            logger.LogWarning($"A synced file was not published: {result.Outcome}, {result.ErrorCode}.");
            return (null, result.ErrorCode == PublishCodes.NoSpace, false);
        }

        var known = await writer.ExecuteAsync(c =>
        {
            if (c.Scalar<long?>("SELECT id FROM file WHERE sha256 = @s AND publish_state = 'published' ORDER BY id LIMIT 1", ("@s", hash)) is not { } published)
                return null;
            // The library had these bytes under another track: the one that lost its file has them too.
            if (copy.Into != 0)
                PublishJournal.LinkTrack(c, copy.Into, published);
            var row = c.Query(
                """
                SELECT t.id, t.recording_id, t.state, t.uid FROM track_file tf JOIN track t ON t.id = tf.track_id
                WHERE tf.file_id = @f AND t.state <> 'deleted' ORDER BY t.id = @into DESC, t.state = 'active' DESC, tf.is_primary DESC, t.id LIMIT 1
                """, r => (Track: r.GetInt64(0), Recording: r.GetInt64(1), State: r.GetString(2), Uid: r.GetString(3)), ("@f", published), ("@into", copy.Into)).FirstOrDefault();
            if (row.Track == 0)
                return null;
            var isNew = row.Track > last;
            if (isNew)
                row.Uid = Name(c, row.Track, copy);
            if (isNew || copy.Into != 0)
                SyncChanges.Stamp(c, SyncChanges.Track, row.Track, peer, at);
            // The words of a corrected file are a correction here too, also when the connection breaks before the end of the sync.
            if (isNew && track.EditedAt > 0 && TagsOf(c, row.Track) == track.Tags)
                SyncChanges.Stamp(c, SyncChanges.Tags, published, peer, SyncGuard.Move(track.EditedAt, -shift));
            Remember(c, peer, new(SyncChanges.Track, row.Uid, track.Uid, hash));
            var has = c.Scalar<string>("SELECT outcome FROM lyrics WHERE recording_id = @r", ("@r", row.Recording)) is "synced" or "plain";
            if (!has && (file.Synced ?? file.Lyrics) is not null)
            {
                LyricsRepository.SaveLookup(c, row.Recording, file.Synced is null ? LyricsOutcome.Plain : LyricsOutcome.Synced, new(file.Lyrics, file.Synced), "",
                    Now, null, file.Source is { Length: > 0 and < 20 } source && source.All(char.IsAsciiLetterLower) && source != "tag" ? source : "lrclib");
            }

            return new Taken(row.Track, row.Uid, hash, isNew || copy.Into != 0, row.State == "trashed");
        }, token).ConfigureAwait(false);
        if (known is { IsInTrash: true })
            await commands.MoveTracksAsync([known.Track], trash: false, (_, _) => true, (c, id) => SyncChanges.Stamp(c, SyncChanges.Track, id, peer, at)).ConfigureAwait(false);
        return (known, false, false);
    }

    /// <summary>
    /// A received track in this library: whether the plan speaks of it, or it was here under another track.
    /// </summary>
    internal sealed record Taken(long Track, string Uid, string File, bool IsPlanned, bool IsInTrash);

    private static SyncTags? TagsOf(SqliteConnection c, long track) => c.Query(
        """
        SELECT coalesce(t.title_override, rec.title), ar.name, r.title, aa.name FROM track t JOIN recording rec ON rec.id = t.recording_id
        LEFT JOIN release r ON r.id = t.release_id
        LEFT JOIN artist aa ON aa.id = r.album_artist_id
        LEFT JOIN artist ar ON ar.kind <> 'unknown'
            AND ar.id = (SELECT ra.artist_id FROM recording_credit ra WHERE ra.recording_id = rec.id AND ra.role = 'primary' ORDER BY ra.position LIMIT 1)
        WHERE t.id = @t
        """, r => new SyncTags(r.GetStringOrNull(0), r.GetStringOrNull(1), r.GetStringOrNull(2), r.GetStringOrNull(3)), ("@t", track)).FirstOrDefault();

    // A track that was purged here and comes back is that track again, for every device that knew it. A new one takes the name it has there, so a
    // third device sees that both are one.
    private static string Name(SqliteConnection c, long track, TrackCopy copy)
    {
        var uid = copy.Track.Uid;
        if (copy.Former != 0 && c.Scalar<string>("SELECT uid FROM track WHERE id = @t AND state = 'deleted'", ("@t", copy.Former)) is { } former)
        {
            uid = former;
            c.Execute("UPDATE track SET uid = lower(hex(randomblob(16))) WHERE id = @t", ("@t", copy.Former));
            c.Execute("DELETE FROM sync_change WHERE kind = 'track' AND key = CAST(@t AS TEXT)", ("@t", copy.Former));
            c.Execute("UPDATE sync_pair SET whole = 0 WHERE kind = 'track' AND uid = @u", ("@u", uid));
        }

        c.Execute("UPDATE track SET uid = @u WHERE id = @t AND NOT EXISTS (SELECT 1 FROM track WHERE uid = @u)", ("@u", uid), ("@t", track));
        return c.Scalar<string>("SELECT uid FROM track WHERE id = @t", ("@t", track))!;
    }

    private static string HashOf(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexStringLower(SHA256.HashData(stream));
    }

    /// <summary>
    /// Removes what was received of a file.
    /// </summary>
    /// <param name="peer">
    /// The ID of the other device.
    /// </param>
    /// <param name="track">
    /// The track of the other device.
    /// </param>
    internal void Discard(string peer, SyncTrack track)
    {
        var folder = Path.GetDirectoryName(PartOf(peer, track))!;
        if (Directory.Exists(folder))
            Directory.Delete(folder, recursive: true);
    }

    /// <summary>
    /// Puts a picture beside the tracks of an album that have none.
    /// </summary>
    /// <param name="picture">
    /// The received picture.
    /// </param>
    /// <param name="tracks">
    /// The tracks of this library.
    /// </param>
    /// <param name="token">
    /// Stops the work.
    /// </param>
    /// <returns>
    /// A task that ends when it is there, or was refused.
    /// </returns>
    internal async Task CoverAsync(byte[] picture, IReadOnlyList<long> tracks, CancellationToken token)
    {
        var path = Path.Combine(Folder, "cover");
        await File.WriteAllBytesAsync(path, picture, token).ConfigureAwait(false);
        try
        {
            await covers.PublishAsync([new CoverCandidate("cover", path, picture.Length)], tracks, token).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning($"A synced cover was not published ({exception.GetType().Name}).");
        }
        finally
        {
            File.Delete(path);
        }
    }

    /// <summary>
    /// Removes what broken syncs with a device received, once everything of it has arrived. What the publisher still keeps for another try stays.
    /// </summary>
    /// <param name="peer">
    /// The ID of the device.
    /// </param>
    /// <returns>
    /// A task that ends when it is removed.
    /// </returns>
    internal async Task CleanAsync(string peer)
    {
        var own = FolderOf(peer);
        if (!Directory.Exists(own))
            return;
        var waiting = await writer.Database.ReadAsync(c => c.Query("SELECT source_path FROM publish_job WHERE staging = 1 AND state <> 'published'",
            r => Path.GetDirectoryName(r.GetString(0)))).ConfigureAwait(false);
        foreach (var folder in Directory.GetDirectories(own).Except(waiting, StringComparer.Ordinal))
            Directory.Delete(folder!, recursive: true);
        if (!Directory.EnumerateFileSystemEntries(own).Any())
            Directory.Delete(own);
    }

    /// <summary>
    /// What a sync is doing to this library: who the other device is, up to which change the library was read, and how its clock differs from the
    /// times of the plan.
    /// </summary>
    internal sealed record Work(string Peer, long Top, long Shift)
    {
        /// <summary>
        /// The tracks whose tags were changed here.
        /// </summary>
        public HashSet<long> Changed { get; } = [];

        /// <summary>
        /// Changes that are neither tags nor marks of one track.
        /// </summary>
        public int Others { get; set; }

        public int Trashed { get; set; }

        public int Restored { get; set; }

        public int Failed { get; set; }

        /// <summary>
        /// The hashes of the files that have other tags now.
        /// </summary>
        public Dictionary<long, string> Files { get; } = [];

        /// <summary>
        /// The uids of the new playlists and of the playlists they are copies of.
        /// </summary>
        public List<Pair> Playlists { get; } = [];

        /// <summary>
        /// The tracks of playlists that could not be written: their places are not known to both sides yet.
        /// </summary>
        public HashSet<SyncRef> Loose { get; } = [];

        internal long At(long at) => SyncGuard.Move(at, -Shift);
    }

    /// <summary>
    /// Does what has to come before the copies: a track that leaves, comes back or gets another name must not be mistaken for one that arrives.
    /// Each change looks once more, in its own transaction, whether the owner did something newer meanwhile; that stays, and the next sync sees it.
    /// </summary>
    /// <param name="plan">
    /// The plan of this side.
    /// </param>
    /// <param name="work">
    /// The sync.
    /// </param>
    /// <param name="progress">
    /// Hears how many of the changes are done.
    /// </param>
    /// <param name="token">
    /// Stops between two changes.
    /// </param>
    /// <returns>
    /// A task that ends when it is done.
    /// </returns>
    internal async Task PrepareAsync(SidePlan plan, Work work, Action<int, int>? progress, CancellationToken token)
    {
        if (plan.Restores.Count > 0)
        {
            var times = plan.Restores.ToDictionary(r => r.Track, r => work.At(r.At));
            work.Restored = (await commands.MoveTracksAsync([.. times.Keys], trash: false, (c, id) => !SyncChanges.IsNewer(c, SyncChanges.Track, id, work.Top),
                (c, id) => SyncChanges.Stamp(c, SyncChanges.Track, id, work.Peer, times[id])).ConfigureAwait(false)).Count;
        }

        token.ThrowIfCancellationRequested();
        if (plan.Trash.Count > 0)
        {
            var removals = plan.Trash.ToDictionary(r => r.Track);
            work.Trashed = (await commands.MoveTracksAsync([.. removals.Keys], trash: true,
                (c, id) => !SyncChanges.IsNewer(c, SyncChanges.Track, id, work.Top) && HasOnly(c, id, removals[id].Files),
                (c, id) => SyncChanges.Stamp(c, SyncChanges.Track, id, work.Peer, work.At(removals[id].At), gone: true)).ConfigureAwait(false)).Count;
        }

        // A lost file comes back with the words it has on the other device.
        var words = plan.CopiedTags.Where(change => change.Track.Here != 0).ToList();
        if (words.Count > 0)
        {
            await writer.ExecuteAsync(c =>
            {
                foreach (var (track, (title, artist, album, albumArtist), at) in words)
                {
                    c.Execute("INSERT OR REPLACE INTO sync_words (track_id, title, artist, album, album_artist, at, top, origin) VALUES (@t, @title, @artist, @album, @aa, @at, @top, @o)",
                        ("@t", track.Here), ("@title", title), ("@artist", artist), ("@album", album), ("@aa", albumArtist), ("@at", work.At(at)), ("@top", work.Top), ("@o", work.Peer));
                }
            }, token).ConfigureAwait(false);
        }

        var done = 0;
        foreach (var change in plan.Tags)
        {
            token.ThrowIfCancellationRequested();
            progress?.Invoke(done++, plan.Tags.Count);
            await WriteTagsAsync(change.Track.Here, change, work).ConfigureAwait(false);
        }
    }

    // A sync broke off after a file had come back and before it got the words of its track.
    private async Task FinishWordsAsync()
    {
        foreach (var (change, work) in await writer.Database.ReadAsync(c => c.Query("SELECT track_id, title, artist, album, album_artist, at, top, origin FROM sync_words ORDER BY track_id",
            r => (new TagChange(new(r.GetInt64(0), 0), new(r.GetStringOrNull(1), r.GetStringOrNull(2), r.GetStringOrNull(3), r.GetStringOrNull(4)), r.GetInt64(5)),
                new Work(r.GetString(7), r.GetInt64(6), 0)))).ConfigureAwait(false))
        {
            await WriteTagsAsync(change.Track.Here, change, work, isCopy: true).ConfigureAwait(false);
            if (work.Failed == 0)
                await ForgetWordsAsync(change.Track.Here).ConfigureAwait(false);
        }
    }

    private Task ForgetWordsAsync(long track) => writer.ExecuteAsync(c => c.Execute("DELETE FROM sync_words WHERE track_id = @t", ("@t", track)));

    // The files are the ones that were compared, and the owner did not hide the track since.
    private static bool HasOnly(SqliteConnection c, long track, string[] known)
    {
        var now = c.Query("SELECT f.sha256 FROM track_file tf JOIN file f ON f.id = tf.file_id WHERE tf.track_id = @t", r => r.GetStringOrNull(0), ("@t", track));
        return now.TrueForAll(hash => hash is not null && known.Contains(hash)) && c.Scalar<long>(
            "SELECT EXISTS (SELECT 1 FROM track t LEFT JOIN release r ON r.id = t.release_id WHERE t.id = @t AND (t.hidden_at IS NOT NULL OR r.hidden_at IS NOT NULL))", ("@t", track)) == 0;
    }

    /// <summary>
    /// Does everything that is left after the copies.
    /// </summary>
    /// <param name="plan">
    /// The plan of this side.
    /// </param>
    /// <param name="copied">
    /// The tracks that were copied, by their number there.
    /// </param>
    /// <param name="work">
    /// The sync.
    /// </param>
    /// <param name="progress">
    /// Hears how many of the changes are done.
    /// </param>
    /// <param name="token">
    /// Stops between two changes.
    /// </param>
    /// <returns>
    /// A task that ends when it is done.
    /// </returns>
    internal async Task CompleteAsync(SidePlan plan, IReadOnlyDictionary<long, Taken> copied, Work work, Action<int, int>? progress, CancellationToken token)
    {
        var (done, total) = (0, plan.CopiedTags.Count + plan.Flags.Count + plan.Marks.Count + plan.Playlists.Count + plan.Removals.Count);
        void Step()
        {
            token.ThrowIfCancellationRequested();
            progress?.Invoke(done++, total);
        }

        long? Here(SyncRef track) => track.Here != 0 ? track.Here : copied.GetValueOrDefault(track.There)?.Track;

        // A track that did not arrive gets nothing: it is still different the next time. So is one that was here as another track.
        long? Planned(SyncRef track) => track.Here != 0 ? track.Here : copied.GetValueOrDefault(track.There) is { IsPlanned: true } taken ? taken.Track : null;

        foreach (var change in plan.CopiedTags)
        {
            Step();
            if (copied.ContainsKey(change.Track.There) && Planned(change.Track) is { } track)
            {
                var failed = work.Failed;
                await WriteTagsAsync(track, change, work, isCopy: true).ConfigureAwait(false);
                if (change.Track.Here != 0 && work.Failed == failed)
                    await ForgetWordsAsync(track).ConfigureAwait(false);
            }
        }

        foreach (var flag in plan.Flags)
        {
            Step();
            if (Planned(flag.Track) is { } track && await FlagAsync(track, flag, work, token).ConfigureAwait(false) && flag.Track.Here != 0)
                work.Changed.Add(track);
        }

        foreach (var mark in plan.Marks)
        {
            Step();
            work.Others += await MarkAsync(mark, work, token).ConfigureAwait(false) ? 1 : 0;
        }

        foreach (var playlist in plan.Playlists)
        {
            Step();
            work.Others += await PlaylistAsync(playlist, plan.Shared, Here, work, token).ConfigureAwait(false) ? 1 : 0;
        }

        foreach (var removal in plan.Removals)
        {
            Step();
            work.Others += await RemoveAsync(removal, work, token).ConfigureAwait(false) ? 1 : 0;
        }

        if (plan.Times.Count > 0)
        {
            await writer.ExecuteAsync(c =>
            {
                foreach (var time in plan.Times.Where(time => !SyncChanges.IsNewer(c, SyncChanges.Track, time.Track, work.Top)))
                {
                    if (time.IsNew)
                        SyncChanges.Stamp(c, SyncChanges.Track, time.Track, work.Peer, work.At(time.At));
                    else
                        SyncChanges.Retime(c, SyncChanges.Track, time.Track, work.At(time.At), time.IsGone);
                }
            }, token).ConfigureAwait(false);
        }

        if (plan.Flags.Count + plan.Marks.Count > 0)
        {
            await favorites.RefreshAsync(token).ConfigureAwait(false);
            reactions.Forgotten();
        }

        if (plan.Playlists.Count + plan.Removals.Count > 0)
            playlists.Notify();
        if (work.Changed.Count > 0)
            events.Raise(new([.. work.Changed], LibraryChangeKind.Updated));
        progress?.Invoke(total, total);
    }

    /// <summary>
    /// What both sides have after this sync, as this side writes it down.
    /// </summary>
    /// <param name="plan">
    /// The plan of this side.
    /// </param>
    /// <param name="copied">
    /// The tracks that were copied here, by their number there.
    /// </param>
    /// <param name="given">
    /// The uids the other side gave to what it copied, by the number here.
    /// </param>
    /// <param name="work">
    /// The sync.
    /// </param>
    /// <returns>
    /// The pairs. What did not arrive is not among them.
    /// </returns>
    internal static List<Pair> PairsAfter(SidePlan plan, IReadOnlyDictionary<long, Taken> copied, IReadOnlyDictionary<long, string> given, Work work)
    {
        var pairs = new List<Pair>();
        foreach (var pair in plan.Pairs)
        {
            var taken = copied.GetValueOrDefault(pair.Track.There);
            var there = pair.There ?? given.GetValueOrDefault(pair.Track.Here);
            if ((pair.Uid ?? taken?.Uid) is { } uid && there is not null)
            {
                // The tags of the file may have changed in this sync.
                var seen = taken?.File ?? pair.File;
                pairs.Add(new(SyncChanges.Track, uid, there, seen is null ? null : work.Files.GetValueOrDefault(taken?.Track ?? pair.Track.Here) ?? seen,
                    pair.Whole || !work.Loose.Contains(pair.Track)));
            }
        }

        pairs.AddRange(plan.PlaylistPairs.Select(p => new Pair(SyncChanges.Playlist, p.Uid, p.There)));
        pairs.AddRange(work.Playlists);
        return pairs;
    }

    private async Task WriteTagsAsync(long track, TagChange change, Work work, bool isCopy = false)
    {
        var (file, former) = await writer.Database.ReadAsync(c => c.Scalar<long?>("SELECT file_id FROM track_file WHERE track_id = @t AND is_primary = 1", ("@t", track)) is { } id
            ? (id, SyncChanges.TagsOf(c, id)) : (0, null)).ConfigureAwait(false);
        if (file == 0 || await tags.ReadAsync(track).ConfigureAwait(false) is not { } form)
            return;
        var watch = new FileRewriter.EditWatch((c, id) => !SyncChanges.IsNewer(c, SyncChanges.Tags, id, work.Top),
            (c, id) => SyncChanges.Stamp(c, SyncChanges.Tags, id, work.Peer, work.At(change.At)));
        var edited = form.Tags with { Title = change.Tags.Title, Artist = change.Tags.Artist, Album = change.Tags.Album, AlbumArtist = change.Tags.AlbumArtist,
            TrackNumber = change.Number ?? form.Tags.TrackNumber };
        if (edited == form.Tags)
        {
            await writer.ExecuteAsync(c =>
            {
                if (!watch.Allows(c, file))
                    return;
                if (isCopy)
                    watch.Done(c, file);
                else
                    SyncChanges.Retime(c, SyncChanges.Tags, file, work.At(change.At));
            }).ConfigureAwait(false);
            return;
        }

        var result = await tags.SaveTrackAsync(track, edited, form.Tags, watch).ConfigureAwait(false);
        if (result is { Failed: 0, Changed: > 0 })
        {
            if (!isCopy)
                work.Changed.Add(track);
            if (await writer.Database.ReadAsync(c => c.Scalar<string>("SELECT sha256 FROM file WHERE id = @f", ("@f", file))).ConfigureAwait(false) is { } hash)
                work.Files[track] = hash;
        }
        else if (result.Result == OwnerTagResult.Failed)
        {
            // The file refused the words: the library has the former ones, with their former time, and the next sync tries again.
            work.Failed++;
            await writer.ExecuteAsync(c => SyncChanges.PutBack(c, file, former)).ConfigureAwait(false);
        }
    }

    private async Task<bool> FlagAsync(long track, FlagChange flag, Work work, CancellationToken token)
    {
        var at = work.At(flag.At);
        if (flag.Kind == SyncFlagKind.Thumb)
        {
            return await reactions.SetAsync(track, flag.Value switch { > 0 => TasteReaction.MoreLike, < 0 => TasteReaction.LessLike, _ => null }, at,
                c => !SyncChanges.IsNewer(c, SyncChanges.Thumb, track, work.Top),
                (c, isSet) => Note(c, SyncChanges.Thumb, track, isSet, flag.Value == 0), token).ConfigureAwait(false);
        }

        var kind = flag.Kind == SyncFlagKind.Like ? FeedbackKind.Like : FeedbackKind.Never;
        return await writer.ExecuteAsync(c =>
        {
            if (c.Scalar<long?>("SELECT recording_id FROM track WHERE id = @t", ("@t", track)) is not { } recording)
                return false;
            var key = $"recording:{kind.ToCode()}:{recording}";
            if (SyncChanges.IsNewer(c, SyncChanges.Feedback, key, work.Top))
                return false;
            var done = flag.Value != 0
                ? FeedbackRepository.AddIfMissingCore(c, FeedbackTargetType.Recording, recording, kind, at, Surface, track).Added
                : FeedbackRepository.RemoveCore(c, FeedbackTargetType.Recording, recording, kind) is not null;
            if (done && kind == FeedbackKind.Like)
                TransferContributions.OwnerHeart(c, recording, removed: flag.Value == 0);
            Note(c, SyncChanges.Feedback, key, done, flag.Value == 0);
            return done;
        }, token).ConfigureAwait(false);

        void Note(SqliteConnection c, string what, object key, bool isChange, bool gone)
        {
            if (isChange)
                SyncChanges.Stamp(c, what, key, work.Peer, at, gone);
            else
                SyncChanges.Retime(c, what, key, at, gone);
        }
    }

    private Task<bool> MarkAsync(SyncMark mark, Work work, CancellationToken token) => writer.ExecuteAsync(c =>
    {
        var (type, kind, at) = (FeedbackCodes.ParseTargetType(mark.Type), mark.Kind == "like" ? FeedbackKind.Like : FeedbackKind.Never, work.At(mark.At));
        var done = false;
        // An album the library does not have yet is asked for again by the next sync.
        foreach (var id in Marked(c, mark, type))
        {
            var key = $"{mark.Type}:{mark.Kind}:{id}";
            if (SyncChanges.IsNewer(c, SyncChanges.Feedback, key, work.Top))
                continue;
            var isChange = mark.On ? FeedbackRepository.AddIfMissingCore(c, type, id, kind, at, Surface, null).Added : FeedbackRepository.RemoveCore(c, type, id, kind) is not null;
            if (isChange)
                SyncChanges.Stamp(c, SyncChanges.Feedback, key, work.Peer, at, gone: !mark.On);
            else
                SyncChanges.Retime(c, SyncChanges.Feedback, key, at, gone: !mark.On);
            done |= isChange;
        }

        return done;
    }, token);

    // An artist or a style can be excluded without being in the library. A removed mark goes from every row of the name.
    private static List<long> Marked(SqliteConnection c, SyncMark mark, FeedbackTargetType type)
    {
        if (mark is { Type: "artist", Kind: "never" })
        {
            return mark.On ? [TasteReactions.ArtistId(c, mark.Name, mark.Mbid)]
                : TasteReactions.ArtistNever(c, mark.Name, mark.Mbid, null) is { } target ? [target.Id] : [];
        }

        if (mark is { Type: "style", Kind: "never", On: true })
            return [TasteReactions.StyleId(c, mark.Name)];
        var (name, artist) = (NameNormalizer.Normalize(mark.Name), NameNormalizer.Normalize(mark.Artist));
        var rows = c.Query(MarkNames, r => (Type: r.GetString(0), Id: r.GetInt64(1), Name: r.GetString(2), Artist: r.GetStringOrNull(3), Mbid: r.GetStringOrNull(4)))
            .Where(row => row.Type == mark.Type && (mark.Mbid is not null && row.Mbid == mark.Mbid
                || (row.Mbid is null || mark.Mbid is null) && NameNormalizer.Normalize(row.Name) == name && NameNormalizer.Normalize(row.Artist) == artist)).ToList();
        if (!mark.On)
            return rows.ConvertAll(row => row.Id);
        if (rows.Count > 0)
            return [rows.OrderByDescending(row => row.Mbid is not null && row.Mbid == mark.Mbid).First().Id];
        // An album without an identifier gets its row the way a like given here makes it.
        return type == FeedbackTargetType.ReleaseGroup && c.Scalar<long?>(
            "SELECT r.id FROM release r JOIN artist a ON a.id = r.album_artist_id WHERE r.title_norm = @t AND a.name_norm = @a ORDER BY r.release_group_id IS NULL, r.id LIMIT 1",
            ("@t", name), ("@a", artist)) is { } release && FavoritesService.EnsureReleaseGroupCore(c, release) is { } group ? [group] : [];
    }

    private Task<bool> PlaylistAsync(PlaylistChange change, HashSet<long> shared, Func<SyncRef, long?> here, Work work, CancellationToken token) => writer.ExecuteAsync(c =>
    {
        var at = work.At(change.At);
        var known = change.Here is null ? null : c.Scalar<long?>("SELECT id FROM playlist WHERE uid = @u", ("@u", change.Here));
        if (change.Here is null ? c.Scalar<long>("SELECT EXISTS (SELECT 1 FROM playlist WHERE uid = @u)", ("@u", change.There)) != 0
            : known is null || SyncChanges.IsNewer(c, SyncChanges.Playlist, change.Here, work.Top))
        {
            work.Loose.UnionWith(change.Tracks);
            return false;
        }

        var uid = change.Here ?? change.There;
        var id = known ?? c.Insert("INSERT INTO playlist (name, name_norm, created_at, modified_at, uid) VALUES (@n, @norm, @at, @at, @u)",
            ("@n", change.Name), ("@norm", NameNormalizer.Normalize(change.Name)), ("@at", at), ("@u", uid));
        var rows = PlaylistService.Items(c, id);
        // What did not arrive is missing here only, and the memory of the pair says so: the other side keeps its entry, and the next sync puts it in.
        var next = Arrange(rows, [.. change.Tracks.Select(here).OfType<long>()], shared, at);
        var isNew = known is null || c.Query("SELECT name, nullif(description, '') FROM playlist WHERE id = @id", r => (r.GetString(0), r.GetStringOrNull(1)), ("@id", id)).Single()
            != (change.Name, change.Description);
        if (!rows.Select(row => row.EntryId).SequenceEqual(next.Select(row => row.EntryId)))
        {
            isNew = true;
            var kept = next.Select(row => row.EntryId).ToHashSet();
            foreach (var row in rows.Where(row => !row.Missing && !kept.Contains(row.EntryId)))
                PlaylistService.SetRemoved(c, id, row, removed: true);
            Rewrite(c, id, next);
        }

        if (isNew)
        {
            c.Execute("UPDATE playlist SET name = @n, name_norm = @norm, description = @d, modified_at = @at WHERE id = @id",
                ("@id", id), ("@n", change.Name), ("@norm", NameNormalizer.Normalize(change.Name)), ("@d", change.Description), ("@at", at));
        }

        if (known is null)
            work.Playlists.Add(new(SyncChanges.Playlist, uid, change.There));
        if (isNew || change.IsNew)
            SyncChanges.Stamp(c, SyncChanges.Playlist, uid, work.Peer, at);
        else
            SyncChanges.Retime(c, SyncChanges.Playlist, uid, at);
        return isNew;
    }, token);

    // The owner deleted it on the other device. It is kept aside with its tracks and its picture, so that it can be brought back.
    private async Task<bool> RemoveAsync(PlaylistRemoval removal, Work work, CancellationToken token)
    {
        var (isRemoved, former) = await writer.ExecuteAsync(c =>
        {
            if (SyncChanges.IsNewer(c, SyncChanges.Playlist, removal.Here, work.Top)
                || c.Query("SELECT id FROM playlist WHERE uid = @u", r => r.GetInt64(0), ("@u", removal.Here)) is not [var id])
            {
                return (false, null);
            }

            var picture = c.Scalar<string?>("SELECT cover_path FROM sync_removed WHERE uid = @u", ("@u", removal.Here));
            c.Execute(
                $"""
                DELETE FROM sync_removed WHERE uid = @u;
                INSERT INTO sync_removed (uid, name, description, created_at, removed_at, {RemovedColumns})
                    SELECT uid, name, description, created_at, @now, {RemovedColumns} FROM playlist WHERE id = @id;
                INSERT INTO sync_removed_item (uid, pos, track_id, added_at, artist, title, album, video_id)
                    SELECT @u, pos, track_id, added_at, artist, title, album, video_id FROM playlist_item WHERE playlist_id = @id;
                """, ("@u", removal.Here), ("@id", id), ("@now", Now));
            foreach (var item in PlaylistService.Items(c, id))
                PlaylistService.SetRemoved(c, id, item, removed: true);
            PinService.Remove(c, new("playlist", id));
            c.Execute("DELETE FROM playlist_item WHERE playlist_id = @id; DELETE FROM playlist WHERE id = @id", ("@id", id));
            SyncChanges.Stamp(c, SyncChanges.Playlist, removal.Here, work.Peer, work.At(removal.At), gone: true);
            return (true, IsPictureUsed(c, picture) ? null : picture);
        }, token).ConfigureAwait(false);
        DeletePicture(former);
        return isRemoved;
    }

    // What a removed playlist keeps besides its words and its tracks. The names are the same in both tables.
    private const string RemovedColumns =
        "cover_path, kind, source, history_import_id, import_batch, import_origin, source_title, composition_hash, origin_label, exclude_from_recs, rules_json, folder_id";

    private static bool IsPictureUsed(SqliteConnection c, string? path) => path is null || c.Scalar<long>(
        "SELECT EXISTS (SELECT 1 FROM playlist WHERE cover_path = @p) OR EXISTS (SELECT 1 FROM sync_removed WHERE cover_path = @p)", ("@p", path)) != 0;

    private void DeletePicture(string? path)
    {
        try
        {
            if (path is not null)
                File.Delete(path);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            logger.LogInformation($"The picture of a removed playlist stays ({exception.GetType().Name}).");
        }
    }

    /// <summary>
    /// The playlists a sync removed here in the last 30 days.
    /// </summary>
    /// <returns>
    /// The playlists, the latest first.
    /// </returns>
    internal async Task<IReadOnlyList<RemovedPlaylist>> RemovedAsync()
    {
        await writer.Ready.ConfigureAwait(false);
        return await writer.Database.ReadAsync(c => c.Query("SELECT uid, name FROM sync_removed WHERE removed_at >= @t ORDER BY removed_at DESC, name",
            r => new RemovedPlaylist(r.GetString(0), r.GetString(1)), ("@t", Now - (long)RemovedLife.TotalMilliseconds))).ConfigureAwait(false);
    }

    /// <summary>
    /// Brings a playlist back that a sync removed. This is the later word of the owner, so the next sync brings it back on the other device too.
    /// </summary>
    /// <param name="uid">
    /// The playlist.
    /// </param>
    /// <returns>
    /// A task that ends when it is there.
    /// </returns>
    internal async Task BringBackAsync(string uid)
    {
        string? former = null;
        await writer.ExecuteAsync(c =>
        {
            if (c.Query("SELECT name FROM sync_removed WHERE uid = @u", r => r.GetString(0), ("@u", uid)) is not [var name])
                return;

            // A sync may have brought it back already, but without what only this device had.
            if (c.Scalar<long>("SELECT EXISTS (SELECT 1 FROM playlist WHERE uid = @u)", ("@u", uid)) != 0)
            {
                c.Execute(
                    """
                    UPDATE playlist SET cover_path = coalesce(playlist.cover_path, r.cover_path), exclude_from_recs = max(playlist.exclude_from_recs, r.exclude_from_recs),
                        folder_id = coalesce(playlist.folder_id, (SELECT id FROM playlist_folder WHERE id = r.folder_id))
                    FROM sync_removed r WHERE r.uid = @u AND playlist.uid = @u
                    """, ("@u", uid));
            }
            else
            {
                // An import made after the removal may have taken its place: then this one is a playlist of its own.
                var id = c.Insert(
                    """
                    INSERT INTO playlist (name, name_norm, description, created_at, modified_at, uid, cover_path, kind, source, history_import_id, import_batch, import_origin,
                        source_title, composition_hash, origin_label, exclude_from_recs, rules_json, folder_id)
                    SELECT r.name, @norm, r.description, r.created_at, @now, r.uid, r.cover_path, coalesce(r.kind, 'manual'),
                        CASE WHEN NOT EXISTS (SELECT 1 FROM playlist p WHERE p.source = r.source AND p.kind <> 'generated') THEN r.source END,
                        r.history_import_id, r.import_batch, r.import_origin, r.source_title,
                        CASE WHEN NOT EXISTS (SELECT 1 FROM playlist p WHERE p.import_origin IS r.import_origin AND p.source_title IS r.source_title
                            AND p.composition_hash = r.composition_hash) THEN r.composition_hash END,
                        r.origin_label, r.exclude_from_recs, r.rules_json, (SELECT id FROM playlist_folder WHERE id = r.folder_id)
                    FROM sync_removed r WHERE r.uid = @u
                    """, ("@norm", NameNormalizer.Normalize(name)), ("@now", Now), ("@u", uid));
                Rewrite(c, id, c.Query(
                    """
                    SELECT i.track_id, i.added_at, i.artist, i.title, i.album, i.video_id FROM sync_removed_item i LEFT JOIN track t ON t.id = i.track_id
                    WHERE i.uid = @u AND (i.track_id IS NULL OR t.state <> 'deleted') ORDER BY i.pos
                    """, r => new PlaylistItem(r.GetInt64OrNull(0) ?? 0, 0, r.GetInt64OrNull(1), r.IsDBNull(0), r.GetStringOrNull(2), r.GetStringOrNull(3), r.GetStringOrNull(4),
                        r.GetStringOrNull(5)), ("@u", uid)));
            }

            former = c.Scalar<string?>("SELECT cover_path FROM sync_removed WHERE uid = @u", ("@u", uid));
            c.Execute("DELETE FROM sync_removed WHERE uid = @u", ("@u", uid));
            if (IsPictureUsed(c, former))
                former = null;
        }).ConfigureAwait(false);
        DeletePicture(former);
        playlists.Notify();
    }

    // The tracks both devices have take the wanted order. What only this device has keeps its place after the track it followed.
    private static List<PlaylistItem> Arrange(List<PlaylistItem> rows, List<long> wanted, HashSet<long> shared, long at)
    {
        var own = new Dictionary<long, List<PlaylistItem>>();
        var entries = new Dictionary<long, Queue<PlaylistItem>>();
        var common = wanted.ToHashSet();
        common.UnionWith(shared);
        long after = 0;
        foreach (var row in rows)
        {
            if (!row.Missing && common.Contains(row.Track))
            {
                after = row.Track;
                (entries.TryGetValue(after, out var queue) ? queue : entries[after] = new()).Enqueue(row);
            }
            else
            {
                (own.TryGetValue(after, out var list) ? list : own[after] = []).Add(row);
            }
        }

        var next = new List<PlaylistItem>();
        void Own(long track)
        {
            if (own.Remove(track, out var list))
                next.AddRange(list);
        }

        Own(0);
        foreach (var track in wanted)
        {
            next.Add(entries.TryGetValue(track, out var queue) && queue.TryDequeue(out var row) ? row : new(track, 0, at));
            Own(track);
        }

        foreach (var list in own.Values)
            next.AddRange(list);
        return next;
    }

    // A new entry has no number yet.
    private static void Rewrite(SqliteConnection c, long id, List<PlaylistItem> rows)
    {
        var free = Math.Max(c.Scalar<long>("SELECT seq FROM sqlite_sequence WHERE name = 'playlist_item'"), c.Scalar<long>("SELECT coalesce(max(entry_id), 0) FROM playlist_item"));
        PlaylistService.Rewrite(c, id, rows.Select(row => row.EntryId != 0 ? row : row with { EntryId = ++free }));
    }
}
