using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;
using PocketMusic.Core.Acquisition;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Library.Favorites;
using PocketMusic.Core.Library.Ui;
using PocketMusic.Core.Text;

namespace PocketMusic.Core.Sources.Imports;

public sealed record TransferCounts(int Playlists = 0, int Tracks = 0, int Hearts = 0, int Wishes = 0, int Albums = 0, int Artists = 0);
public sealed record PastTransfer(string Batch, string Source, long CreatedAt, TransferCounts Counts);
public sealed record TransferRemoval(int Playlists, int Rows, int KeptPlaylists, int Hearts, int AlbumMarks, int Artists,
    int Wishes, int KeptWishes, int Subscriptions);
public sealed record TransferredArtist(string Key, string Name, long? LocalId, string? SourceId, bool Followed, int Tracks = 0);

/// <summary>
/// Plans and applies a transfer using the local library and one serialized write transaction.
/// </summary>
public sealed class AccountTransferService(LibraryDatabase database, LibraryDbWriter writer, WishlistStore wishlist,
    IImportNetworkFactory network, ILogger<AccountTransferService> logger, FavoritesService? favorites = null,
    PlaylistService? playlists = null)
{
    private readonly string _session = Guid.NewGuid().ToString("N");
    private readonly SemaphoreSlim _recovery = new(1, 1);
    private volatile bool _interrupted;
    private bool _recovered;

    internal Action? BeforeCommit { get; set; }
    public int NetworkCreations => network.Creations;

    public static string Source(ExportArchiveKind kind) => kind == ExportArchiveKind.Takeout ? "youtube_music" : "spotify";
    public static string SourceName(string source) => source == "youtube_music" ? "YouTube Music" : "Spotify";

    public async Task<AccountTransferPlan> PlanAsync(LibraryExport export, CancellationToken token = default)
    {
        await writer.Ready.WaitAsync(token).ConfigureAwait(false);
        return await database.ReadAsync(c => Plan(c, export, token), token).ConfigureAwait(false);
    }

    private static AccountTransferPlan Plan(SqliteConnection c, LibraryExport export, CancellationToken token)
    {
        var source = Source(export.Kind);
        var pairs = HistoryMatcher.Match(new ParsedExport(ExportKind.Spotify, ExportProblem.None)
        { Playlists = export.Playlists, Loved = export.SavedTracks }, c, token).ToDictionary(pair => pair.Key);
        var bindings = TransferPlaylists.Load(c, source);
        var bindingNames = bindings.ToDictionary(binding => binding.Id, binding => binding.Aliases
            .Select(alias => AccountTransferPlan.NameKey(alias.Title)).Append(AccountTransferPlan.NameKey(binding.Title)).ToHashSet(StringComparer.Ordinal));
        var entries = bindings.ToDictionary(binding => binding.Id, binding => TransferPlaylists.Entries(c, binding));
        var absent = bindings.Where(binding => binding.PlaylistId is null).Select(binding => binding.Id).ToHashSet();
        var withoutSourceId = bindings.Where(binding => binding.SourceId is null).Select(binding => binding.Id).ToHashSet();
        var trackRows = export.Playlists.Select(TransferPlaylists.Occurrences).ToArray();
        var exact = export.Playlists.Select((list, i) => TransferPlaylists.Exact(bindings, list, trackRows[i])?.Id).ToArray();
        var reserved = exact.OfType<long>().GroupBy(id => id).Where(group => group.Count() == 1).Select(group => group.Key).ToHashSet();
        var plans = new List<TransferPlaylistPlan>();
        for (var i = 0; i < export.Playlists.Count; i++)
        {
            token.ThrowIfCancellationRequested();
            var list = export.Playlists[i];
            var automatic = exact[i] is long id && reserved.Contains(id) ? id : (long?)null;
            var alternatives = bindings.Where(b => (automatic == b.Id || !reserved.Contains(b.Id)) && TransferPlaylists.CompatibleId(b, list))
                .Select(b => new TransferPlaylistCandidate(b.Id, b.Title, TransferPlaylists.Similarity(b, trackRows[i])))
                .OrderByDescending(b => b.Similarity).ThenBy(b => b.Title, NaturalComparer.Instance).ThenBy(b => b.Id).ToArray();
            var name = AccountTransferPlan.NameKey(list.Name);
            var candidates = automatic is null ? alternatives.Where(b => b.Similarity > 0 || bindingNames[b.Id].Contains(name))
                .Take(3).ToArray() : [];
            plans.Add(new(i, list, trackRows[i], automatic, candidates, alternatives, entries, pairs, absent, withoutSourceId));
        }

        var albumChoices = c.Query("""
            SELECT r.id,r.title,a.name,r.date,r.edition_note FROM release r JOIN artist a ON a.id=r.album_artist_id
            WHERE EXISTS(SELECT 1 FROM track t WHERE t.release_id=r.id AND t.state='active')
            """, r => (Key: AlbumKey(r.GetString(2), r.GetString(1)),
                Choice: new TransferLocalChoice(r.GetInt64(0), string.Join(" · ", new[] { r.GetString(1), r.GetStringOrNull(3),
                    r.GetStringOrNull(4) }.Where(s => !string.IsNullOrWhiteSpace(s)))))).ToLookup(a => a.Key, a => a.Choice);
        var aliases = HistoryMatcher.AliasNames(c);
        var artists = c.Query("""
            SELECT a.id,a.name FROM artist a WHERE a.kind='normal' AND (
                EXISTS(SELECT 1 FROM v_track_visible t JOIN recording_artist ra ON ra.recording_id=t.recording_id WHERE ra.artist_id=a.id)
                OR EXISTS(SELECT 1 FROM release r JOIN v_track_visible t ON t.release_id=r.id WHERE r.album_artist_id=a.id))
            ORDER BY a.id
            """, r => new TransferLocalChoice(r.GetInt64(0), r.GetString(1)))
            .SelectMany(a => (aliases.GetValueOrDefault(a.Id) ?? []).Append(a.Title).Select(name => (Key: AccountTransferPlan.NameKey(name), Artist: a)))
            .DistinctBy(entry => (entry.Key, entry.Artist.Id)).ToLookup(a => a.Key, a => a.Artist);
        var states = ItemStates(c, source);
        var items = new List<TransferItemRow>();
        var ownedAlbumKeys = new List<string>();
        foreach (var track in export.SavedTracks)
        {
            var match = pairs[AccountTransferPlan.MatchKey(track)];
            var id = track.SourceId ?? track.VideoId;
            var key = AccountTransferPlan.ItemKey(track.Artist, track.Title, id);
            Add("saved_track", key, match.Title, match.Artist, true, match, match.RecordingId, id);
        }
        foreach (var album in export.Albums)
        {
            var key = AccountTransferPlan.ItemKey(album.Artist, album.Title, album.SourceId);
            var choices = albumChoices[AlbumKey(album.Artist, album.Title)].ToArray();
            if (choices.Length == 1)
                ownedAlbumKeys.Add(key);
            Add("album", key, album.Title, album.Artist, choices.Length < 2, null,
                choices.Length == 1 ? choices[0].Id : null, album.SourceId, choices.Length > 1 ? choices : null);
        }
        foreach (var artist in export.Artists)
        {
            var key = AccountTransferPlan.ItemKey("", artist.Name, artist.SourceId);
            var local = artists[AccountTransferPlan.NameKey(artist.Name)].Take(2).ToArray();
            Add("artist", key, artist.Name, "", export.Kind != ExportArchiveKind.Takeout || local.Length == 1, null,
                local.Length == 1 ? local[0].Id : null, artist.SourceId);
        }

        var plan = new AccountTransferPlan(export, pairs, plans, items.DistinctBy(item => (item.Kind, item.Key)).ToArray());
        plan.OwnedAlbumKeys.UnionWith(ownedAlbumKeys);
        return plan;

        void Add(string kind, string key, string title, string artist, bool selected, PlannedPair? match, long? local, string? id,
            IReadOnlyList<TransferLocalChoice>? choices = null)
        {
            token.ThrowIfCancellationRequested();
            var state = states.GetValueOrDefault((kind, key));
            if (state is "applied" or "observed" or "removed_by_owner")
                return;
            var rowState = AccountTransferPlan.RowState(state);
            items.Add(new(kind, key, title, artist, selected && rowState == TransferRowState.New, rowState, match, local, id, choices));
        }
    }

    private static Dictionary<(string Kind, string Key), string> ItemStates(SqliteConnection c, string source) => c.Query("""
        SELECT i.kind,i.item_key,CASE
            WHEN i.state='undone' AND i.heart=1 AND EXISTS (
                SELECT 1 FROM feedback f WHERE f.target_type='recording' AND f.target_id=i.local_ref AND f.kind='like'
            ) THEN 'observed'
            WHEN i.state='undone' AND i.wishlist_id IS NOT NULL AND EXISTS (
                SELECT 1 FROM external_item w WHERE w.id=i.wishlist_id AND pm_norm(w.title)=pm_norm(i.name)
            ) THEN 'observed'
            WHEN i.state='undone' AND i.kind IN ('album','artist') AND EXISTS (
                SELECT 1 FROM transfer_item other WHERE other.source=i.source AND other.kind=i.kind
                AND (other.item_key=i.item_key OR (i.local_ref IS NOT NULL AND other.local_ref=i.local_ref))
                AND other.state IN ('applied','observed')
            ) THEN 'observed'
            ELSE i.state END
        FROM transfer_item i
        WHERE i.source=@source AND (EXISTS (SELECT 1 FROM transfer_batch b WHERE b.batch_key=i.batch_key) OR i.state IN ('removed_by_owner','undone','skipped'))
        ORDER BY CASE i.state WHEN 'removed_by_owner' THEN 0 WHEN 'applied' THEN 1 WHEN 'observed' THEN 1 ELSE 2 END,i.id DESC
        """, r => (Kind: r.GetString(0), Key: r.GetString(1), State: r.GetString(2)), ("@source", source))
        .DistinctBy(row => (row.Kind, row.Key)).ToDictionary(row => (row.Kind, row.Key), row => row.State);

    private static string AlbumKey(string artist, string title) =>
        AccountTransferPlan.NameKey(artist) + "|" + AccountTransferPlan.NameKey(title);

    public async Task<PastTransfer?> ApplyAsync(AccountTransferPlan plan, TransferSelection selected, CancellationToken token = default)
    {
        if (selected.Count == 0 || plan.Export.Problem != ExportProblem.None || plan.Playlists.Any(list => list.RequiresAnswer))
            return null;

        var selection = new TransferSelection(selected.Tracks.ToHashSet(), selected.Playlists.ToHashSet(),
            selected.Items.ToHashSet(), new Dictionary<string, long>(selected.AlbumChoices), selected.Switches);
        var answers = plan.Playlists.ToDictionary(list => list.Index, list => (list.Binding, list.HasBindingChange));
        var pairs = plan.Pairs.ToDictionary(entry => entry.Key, entry => entry.Value.Copy());
        var batch = _session + "-" + Guid.NewGuid().ToString("N");
        var source = Source(plan.Export.Kind);
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        await writer.ExecuteAsync(c => c.Execute("""
            INSERT INTO transfer_batch(batch_key,source,file_hash,created_at,state) VALUES(@batch,@source,@hash,@now,'started')
            """, ("@batch", batch), ("@source", source), ("@hash", plan.Export.FileHash), ("@now", now)), token).ConfigureAwait(false);

        TransferCounts? counts;
        try
        {
            counts = await writer.ExecuteAsync<TransferCounts?>(c =>
            {
                var written = Write(c, plan, selection, answers, pairs, batch, source, now);
                BeforeCommit?.Invoke();
                if (!selection.Playlists.Any(index => answers[index].HasBindingChange) &&
                    c.Scalar<int>("""
                    SELECT EXISTS(SELECT 1 FROM transfer_entry WHERE batch_key=@batch)
                        OR EXISTS(SELECT 1 FROM transfer_item WHERE batch_key=@batch)
                        OR EXISTS(SELECT 1 FROM transfer_playlist WHERE created_batch=@batch AND playlist_id IS NOT NULL)
                    """, ("@batch", batch)) == 0)
                {
                    c.Execute("DELETE FROM transfer_batch WHERE batch_key=@batch", ("@batch", batch));
                    return null;
                }
                c.Execute("UPDATE transfer_batch SET state='applied',counts_json=@counts WHERE batch_key=@batch",
                    ("@counts", JsonSerializer.Serialize(written, TransferJson.Default.TransferCounts)), ("@batch", batch));
                return written;
            }, token).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            logger.LogError(exception, "Account transfer {Batch} was rolled back.", batch);
            try
            {
                await writer.ExecuteAsync(c => c.Execute(
                    "DELETE FROM transfer_batch WHERE batch_key=@batch AND state='started'", ("@batch", batch)))
                    .ConfigureAwait(false);
            }
            catch (Exception cleanupError)
            {
                logger.LogWarning(cleanupError, "Could not clear the start marker for account transfer {Batch}.", batch);
            }
            throw;
        }

        if (counts is null)
            return null;
        await NotifyAsync().ConfigureAwait(false);
        return new(batch, source, now, counts);
    }

    private static TransferCounts Write(SqliteConnection c, AccountTransferPlan plan, TransferSelection selection,
        Dictionary<int, (long? Binding, bool HasBindingChange)> answers, Dictionary<string, PlannedPair> pairs, string batch, string source, long now)
    {
        var playlistCount = 0;
        var tracks = 0;
        var hearts = 0;
        var albums = 0;
        var artists = 0;
        var wishes = new HashSet<long>();
        var usedBindings = new HashSet<long>();
        var states = ItemStates(c, source);
        var label = "Перенос из " + SourceName(source);
        var bindings = TransferPlaylists.Load(c, source).ToDictionary(binding => binding.Id);
        foreach (var list in plan.Playlists)
        {
            var export = list.Export;
            var exact = TransferPlaylists.Exact(bindings.Values.Where(b => b.CreatedBatch != batch), export, list.Occurrences);
            if (export.SourceId is { } sourceId && bindings.Values.Any(b => b.SourceId == sourceId && usedBindings.Contains(b.Id)))
                continue;
            var (answer, bindingChange) = answers[list.Index];
            var binding = (answer is long id && id != 0
                ? bindings.GetValueOrDefault(id) ?? (id < 0 ? bindings.Values.FirstOrDefault(b => b.PlaylistId == -id) : null)
                : null);
            if (binding is not null && !TransferPlaylists.CompatibleId(binding, export))
                binding = null;
            binding ??= answer != 0 ? exact : null;
            if (binding is not null && !usedBindings.Add(binding.Id))
                continue;
            var candidates = binding is null ? [] : TransferPlaylists.Entries(c, binding);
            var matches = TransferPlaylists.Match(list.Occurrences, candidates);
            var writeRows = list.Occurrences.Where((_, i) => selection.Tracks.Contains((list.Index, i))
                && matches[i]?.State is not ("applied" or "removed_by_owner")).Any();
            if (binding is null && list.Occurrences.Length == 0 && !selection.Playlists.Contains(list.Index))
                continue;
            if (bindingChange && !selection.Playlists.Contains(list.Index) && !writeRows)
                continue;
            var bindingId = TransferPlaylists.Bind(c, binding, source, export, batch);
            usedBindings.Add(bindingId);
            var alias = new TransferPlaylists.Alias(export.Name, TransferPlaylists.Composition(list.Occurrences),
                list.Occurrences.Select(row => row.Key).ToArray());
            TransferPlaylists.SaveAlias(c, bindingId, alias);

            var playlist = binding?.PlaylistId;
            var existingPlaylist = playlist is not null;
            var before = tracks;
            if (playlist is null && (writeRows || selection.Playlists.Contains(list.Index)))
            {
                playlist = TransferPlaylists.EnsurePlaylist(c, bindingId, null, export.Name, label, batch, now);
                playlistCount++;
            }
            TransferPlaylists.Remember(bindings, binding, bindingId, playlist, export.SourceId, alias, batch);
            var pos = playlist is null ? 0 : c.Scalar<int>(
                "SELECT coalesce(max(pos)+1,0) FROM playlist_item WHERE playlist_id=@id", ("@id", playlist));
            for (var i = 0; i < list.Occurrences.Length; i++)
            {
                var row = list.Occurrences[i];
                var previous = matches[i];
                if (previous is { JournalId: long journal } && previous.Key != row.Key && row.Key.StartsWith("id:", StringComparison.Ordinal))
                    c.Execute("UPDATE transfer_entry SET occurrence_key=@key WHERE id=@id", ("@key", row.Key), ("@id", journal));
                if (previous?.State is "applied" or "removed_by_owner")
                    continue;
                if (!selection.Tracks.Contains((list.Index, i)))
                {
                    if (previous is null)
                        TransferPlaylists.Journal(c, bindingId, row.Key, row.Pair, batch, null, "skipped");
                    continue;
                }
                if (playlist is not long target)
                    continue;
                var match = pairs[AccountTransferPlan.MatchKey(row.Track)];
                var entry = TransferPlaylists.Append(c, target, pos++, row.Track, match, now);
                TransferPlaylists.Journal(c, bindingId, row.Key, row.Pair, batch, entry, "applied");
                tracks++;
                if (match.Applied == MatchBand.Missing && selection.Switches.Wishlist)
                {
                    var key = "wish:" + row.Identity;
                    if (states.GetValueOrDefault(("saved_track", key)) != "removed_by_owner")
                    {
                        var wish = AddTrackWish(match);
                        TransferContributions.Record(c, source, "saved_track", key, null, match.Title, batch,
                            "applied", row.Track.SourceId ?? row.Track.VideoId, wish);
                    }
                }
            }

            if (tracks > before)
            {
                if (existingPlaylist)
                    playlistCount++;
                c.Execute("UPDATE playlist SET modified_at=@now WHERE id=@id", ("@now", now), ("@id", playlist));
            }
        }

        foreach (var item in plan.Items)
        {
            if (states.GetValueOrDefault((item.Kind, item.Key)) is "applied" or "observed" or "removed_by_owner")
                continue;
            if (!selection.Items.Contains((item.Kind, item.Key)))
            {
                if (item.State == TransferRowState.New)
                    TransferContributions.Record(c, source, item.Kind, item.Key, item.LocalId, item.Title, batch, "skipped", item.SourceId);
                continue;
            }

            long? wish = null;
            var local = item.LocalId;
            if (item.Kind == "saved_track" && item.Match is { } preview)
            {
                var match = pairs[preview.Key];
                if (match.Applied == MatchBand.Found && match.RecordingId is long recording && match.TrackId is long track &&
                    selection.Switches.Hearts)
                {
                    if (TransferContributions.AddHeart(c, source, batch, item.Key, item.Title, item.SourceId, recording, track, now))
                        hearts++;
                    continue;
                }
                local = match.Applied == MatchBand.Found ? match.RecordingId : null;
                if (match.Applied == MatchBand.Missing && selection.Switches.Wishlist)
                    wish = AddTrackWish(match);
            }
            if (item.Kind == "album")
            {
                if (item.Choices is { } choices)
                {
                    if (!selection.AlbumChoices.TryGetValue(item.Key, out var choice) || choices.All(option => option.Id != choice))
                        continue;
                    local = choice;
                }
                if (local is null && selection.Switches.Wishlist)
                {
                    wish = WishlistStore.AddImportedRelease(c, batch, label, SourceName(source), item.SourceId, item.Artist, item.Title, now);
                    wishes.Add(wish.Value);
                }
                if (local is not null || wish is not null)
                    albums++;
            }
            if (item.Kind == "artist")
                artists++;
            var state = item.Kind is "album" or "saved_track" && local is null && wish is null ? "skipped" : "applied";
            TransferContributions.Record(c, source, item.Kind, item.Key, local, item.Title, batch, state, item.SourceId, wish);
        }

        return new(playlistCount, tracks, hearts, wishes.Count, albums, artists);

        long AddTrackWish(PlannedPair match)
        {
            var wish = WishlistStore.AddTransferredRecording(c, batch, label, match.Artist, match.Title, match.Album,
                match.DurationMs, match.VideoId, now);
            wishes.Add(wish);
            return wish;
        }
    }

    public async Task<bool> RecoverAsync(CancellationToken token = default)
    {
        await writer.Ready.WaitAsync(token).ConfigureAwait(false);
        await _recovery.WaitAsync(token).ConfigureAwait(false);
        try
        {
            if (!_recovered)
            {
                _interrupted = await writer.ExecuteAsync(c => c.Execute("""
                    DELETE FROM transfer_batch WHERE state='started' AND batch_key NOT GLOB @session
                    """, ("@session", _session + "-*")), token).ConfigureAwait(false) > 0;
                _recovered = true;
            }
            return _interrupted;
        }
        finally
        {
            _recovery.Release();
        }
    }

    public void DismissInterrupted() => _interrupted = false;

    public async Task<IReadOnlyList<PastTransfer>> PastAsync()
    {
        await writer.Ready.ConfigureAwait(false);
        return await database.ReadAsync(c => c.Query("""
            SELECT batch_key,source,created_at,counts_json FROM transfer_batch WHERE state='applied'
            AND NOT EXISTS (SELECT 1 FROM transfer_removed_batch r WHERE r.batch_key=transfer_batch.batch_key)
            ORDER BY created_at DESC
            """, r => new PastTransfer(r.GetString(0), r.GetString(1), r.GetInt64(2),
            JsonSerializer.Deserialize(r.GetString(3), TransferJson.Default.TransferCounts) ?? new()))).ConfigureAwait(false);
    }

    public Task<TransferRemoval> PreviewRemovalAsync(string batch) => database.ReadAsync(c =>
    {
        var rows = c.Query("""
            SELECT p.id,b.created_batch,COUNT(pi.entry_id),
                SUM(CASE WHEN e.id IS NOT NULL THEN 1 ELSE 0 END)
            FROM transfer_playlist b JOIN playlist p ON p.id=b.playlist_id
            LEFT JOIN playlist_item pi ON pi.playlist_id=p.id
            LEFT JOIN transfer_entry e ON e.entry_id=pi.entry_id AND e.batch_key=@batch AND e.state='applied'
            GROUP BY p.id HAVING b.created_batch=@batch OR SUM(CASE WHEN e.id IS NOT NULL THEN 1 ELSE 0 END)>0
            """, r => (Created: r.GetStringOrNull(1), Total: r.GetInt32(2), Removed: r.GetInt32(3)), ("@batch", batch));
        var deleted = rows.Count(row => row.Created == batch && row.Total == row.Removed);
        var hearts = c.Scalar<int>("""
            SELECT count(*) FROM feedback f WHERE f.import_batch=@batch AND NOT EXISTS (
                SELECT 1 FROM transfer_item i WHERE i.heart=1 AND i.local_ref=f.target_id AND i.batch_key<>@batch
                AND i.state IN ('applied','observed'))
            """, ("@batch", batch));
        int VisibleRemoved(string kind) => c.Scalar<int>("""
            SELECT count(*) FROM transfer_item i WHERE i.batch_key=@batch AND i.kind=@kind
            AND i.state IN ('applied','observed') AND (@kind<>'album' OR i.local_ref IS NOT NULL)
            AND NOT EXISTS (SELECT 1 FROM transfer_item other WHERE other.batch_key<>@batch AND other.kind=i.kind
            AND other.source=i.source AND coalesce(other.local_ref,0)=coalesce(i.local_ref,0)
            AND (i.local_ref IS NOT NULL OR other.item_key=i.item_key) AND other.state IN ('applied','observed'))
            """, ("@batch", batch), ("@kind", kind));
        var wishTotal = c.Scalar<int>("SELECT count(*) FROM external_item WHERE json_extract(import_batches,'$.'||json_quote(@batch)) IS NOT NULL",
            ("@batch", batch));
        var wishRemoved = c.Scalar<int>("""
            SELECT count(*) FROM external_item WHERE origin='import'
            AND json_extract(import_batches,'$.'||json_quote(@batch)) IS NOT NULL
            AND json_remove(import_batches,'$.'||json_quote(@batch))='{}' AND NOT EXISTS(
                SELECT 1 FROM download_job j WHERE j.id=external_item.active_download_id AND j.state NOT IN ('imported','failed','cancelled'))
            """, ("@batch", batch));
        var follows = c.Scalar<int>("SELECT count(DISTINCT a.id) FROM artist a JOIN transfer_item i ON coalesce(i.related_artist_id,i.local_ref)=a.id WHERE a.followed=1 AND i.kind='artist' AND i.batch_key=@batch",
            ("@batch", batch));
        return new TransferRemoval(deleted, rows.Sum(row => row.Removed), rows.Count - deleted, hearts, VisibleRemoved("album"),
            VisibleRemoved("artist"), wishRemoved, wishTotal - wishRemoved, follows);
    });

    public async Task RemoveAsync(string batch)
    {
        await writer.ExecuteAsync(c =>
        {
            if (c.Execute("""
                INSERT OR IGNORE INTO transfer_removed_batch(batch_key)
                SELECT batch_key FROM transfer_batch WHERE batch_key=@batch AND state='applied'
                """, ("@batch", batch)) == 0)
                return;
            TransferPlaylists.RemoveBatch(c, batch);
            TransferContributions.Remove(c, batch);
            WishlistStore.RemoveImport(c, batch);
        }).ConfigureAwait(false);
        await NotifyAsync().ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<TransferredArtist>> ArtistsAsync(string source)
    {
        await writer.Ready.ConfigureAwait(false);
        var rows = await database.ReadAsync(c => c.Query("""
            SELECT i.item_key,coalesce(a.name,i.name),a.id,i.source_id,coalesce(f.followed,a.followed,0),
                (SELECT count(*) FROM v_track_visible t
                 WHERE t.recording_id IN (SELECT recording_id FROM recording_artist WHERE artist_id=a.id))
            FROM transfer_item i LEFT JOIN artist a ON a.id=i.local_ref
            LEFT JOIN artist f ON f.id=i.related_artist_id
            WHERE i.source=@source AND i.kind='artist' AND i.state IN ('applied','observed') ORDER BY i.id DESC
            """, r => new TransferredArtist(r.GetString(0), r.GetString(1), r.GetInt64OrNull(2), r.GetStringOrNull(3),
                r.GetInt32(4) != 0, r.GetInt32(5)), ("@source", source))).ConfigureAwait(false);
        return rows.DistinctBy(row => row.Key).OrderBy(row => row.LocalId is null).ThenBy(row => SortName.Compute(row.Name), StringComparer.Ordinal).ToArray();
    }

    public Task<int> ArtistCountAsync() => database.ReadAsync(c => c.Scalar<int>("""
        SELECT count(*) FROM (SELECT DISTINCT source,item_key FROM transfer_item
        WHERE kind='artist' AND state IN ('applied','observed'))
        """));

    public Task<List<string>> AlbumSourcesAsync(long release) => database.ReadAsync(c => c.Query("""
        SELECT DISTINCT source FROM transfer_item WHERE kind='album' AND local_ref=@id AND state IN ('applied','observed')
        ORDER BY source
        """, r => r.GetString(0), ("@id", release)));

    public async Task<LibraryUndo> RemoveArtistAsync(string source, string key)
    {
        var removed = await writer.ExecuteAsync(c =>
        {
            var rows = c.Query("""
                SELECT id,state FROM transfer_item WHERE source=@source AND kind='artist' AND item_key=@key
                AND state IN ('applied','observed')
                """, r => (Id: r.GetInt64(0), State: r.GetString(1)), ("@source", source), ("@key", key));
            foreach (var row in rows)
                c.Execute("UPDATE transfer_item SET state='removed_by_owner' WHERE id=@id", ("@id", row.Id));
            return rows;
        }).ConfigureAwait(false);
        return new LibraryUndo(() => writer.ExecuteAsync(c =>
        {
            foreach (var row in removed)
                c.Execute("""
                    UPDATE transfer_item SET state=@state WHERE id=@id AND state='removed_by_owner'
                    AND batch_key NOT IN (SELECT batch_key FROM transfer_removed_batch)
                    """, ("@state", row.State), ("@id", row.Id));
        }));
    }

    private async Task NotifyAsync()
    {
        wishlist.NotifyChanged();
        playlists?.Notify();
        if (favorites is not null)
            await favorites.RefreshAsync().ConfigureAwait(false);
    }
}
