using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Library.Health;
using PocketMusic.Core.NetworkTracks;
using PocketMusic.Core.Playback;
using PocketMusic.Core.Playback.Journal;
using PocketMusic.Core.Podcasts;
using PocketMusic.Core.Recommendations.Control;
using PocketMusic.Core.Recommendations.Editions;
using PocketMusic.Core.Recommendations.Explanations;
using PocketMusic.Core.Settings;

namespace PocketMusic.Core.Sync;

/// <summary>
/// Reads and writes what two paired devices tell each other in a talk: what plays, the listens, the generated lists, the settings of the
/// recommendations and the podcasts. The library itself has <see cref="SyncLibrary"/>.
/// </summary>
/// <param name="writer">
/// The database.
/// </param>
/// <param name="editions">
/// The generated lists.
/// </param>
/// <param name="settings">
/// The settings.
/// </param>
/// <param name="podcasts">
/// The podcasts.
/// </param>
/// <param name="playing">
/// Tells whether music plays.
/// </param>
/// <param name="time">
/// The clock.
/// </param>
/// <param name="logger">
/// The log.
/// </param>
public sealed partial class SyncMoments(LibraryDbWriter writer, EditionStore editions, ISettingsStore settings, PodcastStore podcasts,
    Metadata.Enrichment.IPlayingTracks playing, TimeProvider time, ILogger<SyncMoments> logger)
{
    private const int PlaysInPart = 2000;
    private const int EpisodesInPart = 200;

    // A longer queue would not fit into one message with the rest: the part around what plays goes over.
    private const int EntriesInQueue = 20_000;

    private const long ShortQueue = 1000;

    private const int ApartInPart = 1000;
    private static readonly TimeSpan AnswerStands = TimeSpan.FromMinutes(1);

    // How long a sync that could not write something waits before it tries again by itself.
    private static readonly TimeSpan TryAgain = TimeSpan.FromHours(6);

    // The recommendations and the one player of both devices. The other settings are about this device: what it may load, how much it may
    // store, how it sounds and looks. A new name here also needs its place in the triggers of sync_setting.
    private static readonly string[] SharedSettings =
    [
        RecommendationSettings.Novelty.Name, RecommendationSettings.ExcludedVersions.Name, RecommendationSettings.ChosenLanguages.Name,
        RecommendationSettings.YearFrom.Name, RecommendationSettings.YearTo.Name, RecommendationSettings.Voice.Name,
        SettingsKeys.Autoplay.Name, SettingsKeys.Crossfade.Name, SettingsKeys.Smooth.Name, SettingsKeys.SoftFades.Name, SettingsKeys.LoudnessMode.Name,
    ];

    // The runs that cannot be taken: their tracks are not here and do not come.
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, byte> _declined = new(StringComparer.Ordinal);

    private long Now => time.GetUtcNow().ToUnixTimeMilliseconds();

    /// <summary>
    /// What this side shares with a device, as the owner has set it there.
    /// </summary>
    internal sealed record Shares(bool Playback, bool Mixes)
    {
        /// <summary>
        /// Whether files of the music are copied.
        /// </summary>
        public bool Music { get; init; } = true;
    }

    /// <summary>
    /// Makes the first word.
    /// </summary>
    /// <param name="peer">
    /// The other device.
    /// </param>
    /// <param name="self">
    /// The ID of this device.
    /// </param>
    /// <param name="shares">
    /// What is shared.
    /// </param>
    /// <param name="isMaking">
    /// Whether generated lists are being made here.
    /// </param>
    /// <returns>
    /// The word.
    /// </returns>
    internal async Task<SyncGreeting> GreetAsync(string peer, string self, Shares shares, bool isMaking)
    {
        await writer.Ready.ConfigureAwait(false);
        return await writer.Database.ReadAsync(c => new SyncGreeting(Now,
            c.Scalar<long?>("SELECT plays FROM sync_peer WHERE id = @p", ("@p", peer)) ?? 0,
            LastPlay(c),
            shares.Playback ? PlayedAt(c) : 0)
        {
            SharesPlayback = shares.Playback, SharesMixes = shares.Mixes, IsMaking = isMaking,
            Mixes = shares.Mixes ? [.. Heads(c, self).Values] : [], Declined = [.. _declined.Keys],
            HasChanges = HasChanges(c, peer), WantsSync = WantsSync(c, peer, shares.Music),
            EpisodesAfter = c.Scalar<string?>("SELECT progress FROM sync_peer WHERE id = @p", ("@p", peer)) ?? "",
        }).ConfigureAwait(false);
    }

    /// <summary>
    /// Tells whether the last sync with a device left something undone here that can be done now.
    /// </summary>
    /// <param name="peer">
    /// The device.
    /// </param>
    /// <param name="music">
    /// Whether files of the music are copied.
    /// </param>
    /// <returns>
    /// Whether another sync is worth it although nothing has changed.
    /// </returns>
    internal async Task<bool> WantsSyncAsync(string peer, bool music)
    {
        await writer.Ready.ConfigureAwait(false);
        return await writer.Database.ReadAsync(c => WantsSync(c, peer, music)).ConfigureAwait(false);
    }

    private bool WantsSync(SqliteConnection c, string peer, bool music) => c.Scalar<long>(
        "SELECT EXISTS (SELECT 1 FROM sync_peer WHERE id = @p AND (unfinished = 2 AND @music OR unfinished = 1 AND last_at < @t))",
        ("@p", peer), ("@music", music), ("@t", Now - (long)TryAgain.TotalMilliseconds)) != 0;

    /// <summary>
    /// Tells whether the library has changed since the last sync with a device; one that never took place is such a change too.
    /// </summary>
    /// <param name="peer">
    /// The device.
    /// </param>
    /// <returns>
    /// Whether a sync has something to tell there.
    /// </returns>
    internal async Task<bool> HasChangesAsync(string peer)
    {
        await writer.Ready.ConfigureAwait(false);
        return await writer.Database.ReadAsync(c => HasChanges(c, peer)).ConfigureAwait(false);
    }

    private static bool HasChanges(SqliteConnection c, string peer) => c.Scalar<long>(
        """
        SELECT NOT EXISTS (SELECT 1 FROM sync_peer WHERE id = @p AND last_at IS NOT NULL)
            OR EXISTS (SELECT 1 FROM sync_change WHERE seq > (SELECT last_seq FROM sync_peer WHERE id = @p) AND origin IS NOT @p)
        """, ("@p", peer)) != 0;

    // A listen that goes on now is told when it is over, and so is everything after it.
    private static long LastPlay(SqliteConnection c) =>
        c.Scalar<long?>("SELECT max(id) FROM play_event WHERE id < coalesce((SELECT min(id) FROM play_event WHERE ended_at_utc IS NULL), 9223372036854775807)") ?? 0;

    /// <summary>
    /// Makes the second word: what the other side is missing.
    /// </summary>
    /// <param name="self">
    /// The ID of this device.
    /// </param>
    /// <param name="mine">
    /// The first word of this side.
    /// </param>
    /// <param name="theirs">
    /// The first word of the other side.
    /// </param>
    /// <param name="ahead">
    /// What the clock there is ahead of the one here, in milliseconds.
    /// </param>
    /// <returns>
    /// The word.
    /// </returns>
    internal async Task<SyncNews> TellAsync(string self, SyncGreeting mine, SyncGreeting theirs, long ahead)
    {
        var isPlaying = playing.IsPlaying;
        await SignAsync(self).ConfigureAwait(false);
        return await writer.Database.ReadAsync(c =>
        {
            var outside = new HashSet<string>(StringComparer.Ordinal);
            var (plays, to, more) = theirs.PlaysAfter < 0 ? ([], 0, false) : Plays(c, self, theirs.PlaysAfter, outside);
            var (episodes, episodesTo, moreEpisodes) = Episodes(c, theirs.EpisodesAfter);
            var news = new SyncNews
            {
                Playback = mine.SharesPlayback && theirs.SharesPlayback && mine.PlaybackAt > theirs.PlaybackAt - ahead ? Playback(c, isPlaying, outside) : null,
                Plays = plays, PlaysTo = to, HasMore = more || moreEpisodes,
                Mixes = mine.SharesMixes && theirs.SharesMixes ? Mixes(c, self, theirs, outside) : [],
                Settings = [.. c.Query("SELECT s.key, a.value, s.at FROM sync_setting s LEFT JOIN app_setting a ON a.key = s.key",
                    r => new NewsSetting(r.GetString(0), r.GetStringOrNull(1), r.GetInt64(2))).Where(s => SharedSettings.Contains(s.Key))],
                Podcasts = [.. PodcastStore.Told(c)], Episodes = episodes, EpisodesTo = episodesTo, Apart = Apart(c),
            };
            return news with { Tracks = Outside(c, outside) };
        }).ConfigureAwait(false);
    }

    // A listen is told with the device it was made on. Written down, that stays true after the journal is restored on another device.
    private async Task SignAsync(string self)
    {
        const string Unsigned =
            """
            FROM play_event e WHERE e.id > coalesce((SELECT max(event_id) FROM sync_play WHERE origin = @self), 0) AND e.id <= @last
                AND NOT EXISTS (SELECT 1 FROM sync_play s WHERE s.event_id = e.id)
            """;
        if (await writer.Database.ReadAsync(c => c.Scalar<long>($"SELECT EXISTS (SELECT 1 {Unsigned})", ("@self", self), ("@last", LastPlay(c)))).ConfigureAwait(false) == 0)
            return;
        await writer.ExecuteAsync(c => c.Execute($"INSERT OR IGNORE INTO sync_play (event_id, origin, at) SELECT e.id, @self, e.started_at_utc {Unsigned}",
            ("@self", self), ("@last", LastPlay(c)))).ConfigureAwait(false);
    }

    // The latest ones, which matter first, and one part after another of all of them for a device that says how far it has come.
    private static (NewsEpisode[] Episodes, string? To, bool More) Episodes(SqliteConnection c, string? after)
    {
        List<(string Mark, NewsEpisode Episode)> Read(string rest, long at, string id) => c.Query(
            $"""
            SELECT g.updated_at || '/' || g.episode_id, p.feed_url, e.guid, g.position_ms, g.played, g.updated_at FROM podcast_progress g JOIN podcast_episode e ON e.id = g.episode_id
            JOIN podcast p ON p.id = g.podcast_id {rest} LIMIT @n
            """, r => (r.GetString(0), new NewsEpisode(r.GetString(1), r.GetString(2), r.GetInt64(3), r.GetBoolean(4), r.GetInt64(5))),
            ("@n", EpisodesInPart), ("@at", at), ("@id", id));

        var latest = Read("ORDER BY g.updated_at DESC", 0, "");
        if (after is null)
            return ([.. latest.Select(e => e.Episode)], null, false);
        var mark = after.Split('/', 2);
        var next = Read("WHERE (g.updated_at, g.episode_id) > (@at, @id) ORDER BY g.updated_at, g.episode_id",
            long.TryParse(mark[0], out var from) ? from : long.MinValue, mark.Length == 2 ? mark[1] : "");
        return ([.. latest.Concat(next).Select(e => e.Episode).Distinct()], next.Count > 0 ? next[^1].Mark : after, next.Count == EpisodesInPart);
    }

    private static NewsTrack[] Outside(SqliteConnection c, HashSet<string> ids)
    {
        var (list, parameters) = Sql.InList(ids.ToArray());
        return [.. c.Query(
            $"""
            SELECT n.id, n.artist, n.title, n.duration_ms, n.version, n.styles_json, n.album, a.mbid, n.copy_json
            FROM network_track n JOIN network_artist a ON a.num = n.artist_num WHERE n.id IN {list}
            """,
            r => new NewsTrack(r.GetString(0), r.GetString(1), r.GetString(2), r.GetInt64(3), r.GetString(4), r.GetString(5))
            {
                Album = r.GetStringOrNull(6), Mbid = r.GetStringOrNull(7), Copy = r.GetStringOrNull(8),
            }, parameters)];
    }

    private NewsPlayback? Playback(SqliteConnection c, bool isPlaying, HashSet<string> outside)
    {
        var state = c.Query("SELECT current_entry_id, position_ms, shuffle, shuffle_seed, repeat_mode, source_type, source_id, source_title, updated_at, ended, autoplay FROM playback_state WHERE id = 1",
            r => (Current: r.GetInt64OrNull(0), Position: r.GetInt64(1), Shuffle: r.GetBoolean(2), Seed: r.GetInt32(3), Repeat: r.GetInt32(4), Type: r.GetStringOrNull(5),
                Id: r.GetStringOrNull(6), Title: r.GetStringOrNull(7), At: r.GetInt64(8), Ended: r.GetBoolean(9), Autoplay: r.GetBoolean(10))).FirstOrDefault();
        var entries = c.Query(
            """
            SELECT q.entry_id, t.uid, q.network_track_id, q.part, q.source_index, q.origin_surface_type, q.origin_initiated_by = 'user', q.origin_surface_id FROM queue_entry q
            LEFT JOIN track t ON t.id = q.track_id WHERE t.uid IS NOT NULL OR q.network_track_id IS NOT NULL ORDER BY q.seq
            """,
            r => (Id: r.GetInt64(0), Entry: new NewsEntry(r.GetStringOrNull(1), r.GetStringOrNull(2), (int)(r.GetString(3) switch
            {
                "manual" => QueuePart.Manual, "autoplay" => QueuePart.Autoplay, _ => QueuePart.Source,
            }), r.GetInt32(4), r.GetString(5), r.GetBoolean(6))
            {
                OfSource = state.Id is { } list && r.GetStringOrNull(7) == list,
            }));
        var current = entries.FindIndex(e => e.Id == state.Current);
        if (current < 0)
            return null;
        if (entries.Count > EntriesInQueue)
        {
            var first = Math.Clamp(current - EntriesInQueue / 10, 0, entries.Count - EntriesInQueue);
            (entries, current) = (entries.GetRange(first, EntriesInQueue), current - first);
        }

        outside.UnionWith(entries.Select(e => e.Entry.Net).OfType<string>());
        // While it plays the position was written down some seconds ago.
        return new(state.At, isPlaying, state.Position + (isPlaying ? Math.Clamp(Now - state.At, 0, 60_000) : 0), current, [.. entries.Select(e => e.Entry)])
        {
            Shuffle = state.Shuffle, Seed = state.Seed, Repeat = state.Repeat, Ended = state.Ended, Autoplay = state.Autoplay, SourceType = state.Type,
            SourceId = SourceThere(c, state.Type, state.Id), SourceTitle = state.Title,
        };
    }

    // The numbers of albums and lists mean something else on the other device; only what has a name of its own goes over.
    private static string? SourceThere(SqliteConnection c, string? type, string? id) => type switch
    {
        PlaybackSurfaces.Playlist => c.Scalar<string?>("SELECT uid FROM playlist WHERE CAST(id AS TEXT) = @id", ("@id", id)),
        Recommendations.RecommendationSurfaces.MyRadio => id,
        Recommendations.RecommendationSurfaces.Radio when id?.StartsWith("track:", StringComparison.OrdinalIgnoreCase) == true =>
            c.Scalar<string?>("SELECT 'track:' || uid FROM track WHERE CAST(id AS TEXT) = @id", ("@id", id[6..])),
        // The devices show the same mixes: one is known by its list, its day and its place.
        _ when EditionCatalog.IssueOf(type is null ? null : new(type, id)) is { } issue =>
            c.Scalar<string?>("SELECT 'issue:' || issue_date || '/' || slot FROM generated_issue WHERE id = @id AND generator = @list", ("@id", issue), ("@list", type)),
        _ => null,
    };

    private static (NewsPlay[] Plays, long To, bool More) Plays(SqliteConnection c, string self, long after, HashSet<string> outside)
    {
        var last = LastPlay(c);
        // A journal that was cleared or restored begins with smaller numbers again. What is there already is not written twice.
        if (last < after)
            after = 0;
        var rows = c.Query(
            """
            SELECT e.id, coalesce(s.origin, @self), coalesce(s.at, e.started_at_utc), t.uid, e.network_track_id, e.started_at_utc, e.session_id, e.tz_offset_min, e.ended_at_utc,
                e.duration_ms, e.played_ms, e.max_pos_ms, e.end_reason, e.surface_type, e.initiated_by = 'user', e.route, e.signal_ignore, e.pause_reason, e.counted,
                e.import_weight, e.outcome, e.signal_factor, e.loved_skip, e.reaction_skip,
                e.excluded OR e.surface_type = 'playlist' AND coalesce(e.surface_id, '') IN (SELECT CAST(id AS TEXT) FROM playlist WHERE exclude_from_recs = 1), e.rec_surface
            FROM play_event e LEFT JOIN sync_play s ON s.event_id = e.id LEFT JOIN track t ON t.id = e.track_id AND t.state <> 'deleted'
            WHERE e.id > @after AND e.id <= @last ORDER BY e.id LIMIT @n
            """,
            r => (Id: r.GetInt64(0), Play: new NewsPlay(r.GetString(1), r.GetInt64(2), r.GetStringOrNull(3), r.GetStringOrNull(4), r.GetInt64(5))
            {
                Session = r.GetString(6), Zone = r.GetInt32(7), Ended = r.GetInt64OrNull(8), Length = r.GetInt64(9), Played = r.GetInt64(10), Furthest = r.GetInt64(11),
                End = r.GetStringOrNull(12), Surface = r.GetString(13), ByUser = r.GetBoolean(14), Route = r.GetString(15), Ignore = r.GetStringOrNull(16),
                Pause = r.GetStringOrNull(17), Counted = r.GetBoolean(18), Weight = r.GetDoubleOrNull(19), Outcome = r.GetStringOrNull(20), Factor = r.GetDouble(21),
                LovedSkip = r.GetBoolean(22), ReactionSkip = r.GetBoolean(23), Excluded = r.GetBoolean(24), List = r.GetStringOrNull(25),
            }), ("@self", self), ("@after", after), ("@last", last), ("@n", PlaysInPart));
        NewsPlay[] plays = [.. rows.Select(row => row.Play).Where(play => play.Uid is not null || play.Net is not null)];
        outside.UnionWith(plays.Select(play => play.Net).OfType<string>());
        var to = rows.Count > 0 ? rows[^1].Id : last;
        return (plays, to, to < last);
    }

    // The last two runs of every list: the one that is shown and the one that waits for its hour.
    private static Dictionary<(string List, string Day), MixHead> Heads(SqliteConnection c, string self) =>
        Heads(c, self, "(SELECT count(DISTINCT n.issue_date) FROM generated_issue n WHERE n.generator = i.generator AND n.issue_date > i.issue_date) < 2")
            .ToDictionary(head => (head.List, head.Day));

    // The run of a day that is here, however old it is.
    private static MixHead? HeadOf(SqliteConnection c, string self, string list, string day) =>
        Heads(c, self, "i.generator = @list AND i.issue_date = @day", ("@list", list), ("@day", day)).FirstOrDefault();

    // A mix that is made anew alone makes another run of the whole day: its time is the one of the last of them.
    private static List<MixHead> Heads(SqliteConnection c, string self, string which, params (string, object?)[] parameters) => c.Query(
        $"""
        SELECT generator, issue_date, coalesce(max(made), @self || ':' || max(created_at)), max(remade), max(provisional), max(state = 'ready'), max(seen_at IS NOT NULL)
        FROM generated_issue i WHERE {which} GROUP BY generator, issue_date
        """,
        r => new MixHead(r.GetString(0), r.GetString(1), r.GetString(2))
        {
            Remade = r.GetBoolean(3), Provisional = r.GetBoolean(4), Ready = r.GetBoolean(5), Seen = r.GetBoolean(6),
        }, [.. parameters, ("@self", self)]);

    private static NewsMix[] Mixes(SqliteConnection c, string self, SyncGreeting theirs, HashSet<string> outside)
    {
        var known = new Dictionary<(string, string), MixHead>();
        foreach (var head in theirs.Mixes)
            known[(head.List, head.Day)] = head;
        var given = Heads(c, self).Values.Where(head => head.Ready && !theirs.Declined.Contains(head.Made) && (!known.TryGetValue((head.List, head.Day), out var there) || head.Beats(there))).ToList();
        return [.. given.Select(head => new NewsMix(head, [.. c.Query(
            """
            SELECT id, slot, visible_from, hint, subtitle, artists_json, cold_start, first_by_sound, facet_model, facet_f16, family FROM generated_issue
            WHERE generator = @list AND issue_date = @day ORDER BY slot
            """,
            r => (Id: r.GetInt64(0), Artists: r.GetStringOrNull(5), Issue: new NewsIssue(r.GetInt32(1), r.GetString(2))
            {
                Hint = r.GetStringOrNull(3), Subtitle = r.GetStringOrNull(4), ColdStart = r.GetBoolean(6), First = r.GetBoolean(7), Model = r.GetStringOrNull(8),
                Center = r.IsDBNull(9) ? null : r.GetFieldValue<byte[]>(9), Family = r.GetStringOrNull(10),
            }), ("@list", head.List), ("@day", head.Day)).Select(row => row.Issue with
            {
                Artists = [.. c.Query("SELECT a.name FROM json_each(CASE WHEN json_valid(@ids) THEN @ids ELSE '[]' END) i JOIN artist a ON a.id = i.value ORDER BY i.key",
                    r => r.GetString(0), ("@ids", row.Artists))],
                Rows = Rows(c, row.Id, outside),
            })]))];
    }

    private static NewsRow[] Rows(SqliteConnection c, long issue, HashSet<string> outside)
    {
        var rows = c.Query(
            $"""
            SELECT t.uid, i.network_track_id, i.reason_json, coalesce(i.score_json, p.score_json), i.offer_id IS NOT NULL, i.offer_json, {EditionStore.OfferColumns}
            FROM generated_issue_item i JOIN generated_issue g ON g.id = i.issue_id
            LEFT JOIN track t ON t.id = i.track_id LEFT JOIN release_offer o ON o.id = i.offer_id
            LEFT JOIN playlist_item p ON p.playlist_id = g.playlist_id AND p.pos = i.pos AND p.track_id = i.track_id
            WHERE i.issue_id = @id ORDER BY i.pos
            """,
            r =>
            {
                var offer = r.GetBoolean(4) && !r.IsDBNull(6) ? EditionStore.ReadOffer(r, 6) : null;
                if (offer is not null && r.GetStringOrNull(5) is { } shown && JsonSerializer.Deserialize(shown, RecommendationJson.Default.OfferSnapshot) is { } came)
                    offer = offer with { Artist = came.Artist, Title = came.Title, Date = came.Date };
                var reason = Explanation.FromJson(r.GetStringOrNull(2));
                return (Reason: reason, Row: new NewsRow(r.GetStringOrNull(0), r.GetStringOrNull(1))
                {
                    Reason = (reason is null ? null : reason with { TrackId = null })?.ToJson(), Score = r.GetStringOrNull(3),
                    // What became of the offer here is of this device.
                    Offer = offer is null ? null : JsonSerializer.Serialize(offer with
                    {
                        Id = 0, ArtistId = null, JobId = null, ExposureId = null, OwnedTrackId = null, Status = OfferStatus.Offered,
                    }, RecommendationJson.Default.ReleaseOffer),
                });
            }, ("@id", issue));
        outside.UnionWith(rows.Select(row => row.Row.Net).OfType<string>());
        return [.. rows.Select(row => row.Reason?.TrackId is { } named
            ? row.Row with { ReasonTrack = c.Scalar<string?>("SELECT uid FROM track WHERE id = @id", ("@id", named)) } : row.Row)];
    }

    /// <summary>
    /// What came with a talk that the caller has to do itself.
    /// </summary>
    /// <param name="Playback">
    /// The queue of the other device in the numbers of this one, or <see langword="null"/> without one.
    /// </param>
    /// <param name="UsedAt">
    /// When it was used last, by the clock here.
    /// </param>
    /// <param name="Waits">
    /// Whether something was left out because its tracks are not here yet.
    /// </param>
    internal sealed record Heard(PlaybackSnapshot? Playback, long UsedAt, bool Waits);

    /// <summary>
    /// Writes what the other side told.
    /// </summary>
    /// <param name="peer">
    /// The other device.
    /// </param>
    /// <param name="self">
    /// The ID of this device.
    /// </param>
    /// <param name="mine">
    /// The first word of this side.
    /// </param>
    /// <param name="theirs">
    /// The first word of the other side.
    /// </param>
    /// <param name="news">
    /// The second word of the other side.
    /// </param>
    /// <param name="ahead">
    /// What the clock there is ahead of the one here, in milliseconds.
    /// </param>
    /// <returns>
    /// What is left to do.
    /// </returns>
    internal async Task<Heard> HearAsync(string peer, string self, SyncGreeting mine, SyncGreeting theirs, SyncNews news, long ahead)
    {
        // One clock is never trusted to say that something was done later than now.
        long Here(long at) => Math.Min(at - ahead, Now);
        await writer.ExecuteAsync(c => Outside(c, news.Tracks)).ConfigureAwait(false);
        // The two libraries are the same: what is not here by now does not come.
        var isSettled = !mine.HasChanges && !theirs.HasChanges;
        if (!isSettled)
            _declined.Clear();
        var waits = await PlaysAsync(peer, self, mine, news, ahead).ConfigureAwait(false);
        if (mine.SharesMixes && theirs.SharesMixes)
            waits |= await MixesAsync(peer, self, theirs.Mixes, news.Mixes, isSettled).ConfigureAwait(false);
        await SettingsAsync(peer, news.Settings, Here).ConfigureAwait(false);
        await PodcastsAsync(peer, news, Here).ConfigureAwait(false);
        await ApartAsync(news.Apart ?? []).ConfigureAwait(false);
        if (news.Playback is not { } playback || !mine.SharesPlayback)
            return new(null, 0, waits && !isSettled);
        var queue = await writer.Database.ReadAsync(c => QueueOf(c, peer, playback)).ConfigureAwait(false);
        // Some of its tracks may come with the next sync of the library: taken as a little older than it is, the whole queue is told again after that.
        var isShort = !isSettled && queue is not null && queue.Queue.Entries.Length < playback.Entries.Length;
        return new(queue, Here(playback.At) - (isShort ? ShortQueue : 0), (waits || isShort || queue is null) && !isSettled);
    }

    // Two copies the owner keeps, or has taken back from a merge: the other device must not make one of them again.
    private string[] Apart(SqliteConnection c)
    {
        // The answer can be taken back while its message is on the screen.
        var answers = c.Query("SELECT subject_key FROM health_dismissal WHERE kind = 'duplicate_pair' AND created_at <= @before ORDER BY created_at DESC LIMIT @n",
            r => r.GetString(0), ("@before", Now - (long)AnswerStands.TotalMilliseconds), ("@n", ApartInPart));
        return [.. answers.Select(key => key.Split('|')).Where(pair => pair.Length == 2).Select(pair => (First: HashOf(c, pair[0]), Second: HashOf(c, pair[1])))
            .Where(pair => pair is { First: not null, Second: not null }).Select(pair => DuplicateFinder.PairKey(pair.First!, pair.Second!)).Distinct()];
    }

    private static string? HashOf(SqliteConnection c, string part) => part.StartsWith("file:", StringComparison.Ordinal)
        ? c.Scalar<string?>("SELECT sha256 FROM file WHERE id = CAST(@id AS INTEGER)", ("@id", part[5..])) : part;

    private async Task ApartAsync(string[] pairs)
    {
        static bool IsHash(string part) => part.Length == 64 && part.All(char.IsAsciiHexDigitLower);

        var told = pairs.Take(ApartInPart).Select(pair => pair.Split('|')).Where(pair => pair.Length == 2 && pair.All(IsHash))
            .Select(pair => DuplicateFinder.PairKey(pair[0], pair[1])).ToHashSet(StringComparer.Ordinal);
        if (told.Count == 0)
            return;
        told.ExceptWith(await writer.Database.ReadAsync(c => c.Query("SELECT subject_key FROM health_dismissal WHERE kind = 'duplicate_pair'", r => r.GetString(0))).ConfigureAwait(false));
        if (told.Count == 0)
            return;
        await writer.ExecuteAsync(c =>
        {
            foreach (var key in told)
                c.Execute("INSERT OR IGNORE INTO health_dismissal (kind, subject_key, created_at) VALUES ('duplicate_pair', @k, @now)", ("@k", key), ("@now", Now));
        }).ConfigureAwait(false);
    }

    private void Outside(SqliteConnection c, NewsTrack[] tracks)
    {
        foreach (var track in tracks)
        {
            if (track.Id.IndexOf(':') is not (> 0 and < 40) || track.Id.Length > 300 || SyncGuard.Text(track.Artist, 300) is not { } artist || SyncGuard.Text(track.Title, 300) is not { } title)
                continue;
            // The copy names the track it is of; another one would be played in its place.
            var copy = track.Copy is { } json && NetworkTrackTable.ReadCopy(json) is { } read && read.Ref == track.Id ? json : null;
            // Not a candidate of its own search: it is here because the other device played or offered it.
            c.Execute(
                """
                INSERT INTO network_track (id, artist_num, artist, title, album, duration_ms, version, styles_json, copy_json, found_at, pooled)
                SELECT @id, @num, @artist, @title, @album, @length, @version, @styles, @copy, @now, 0 WHERE NOT EXISTS (SELECT 1 FROM network_track WHERE id = @id)
                """,
                ("@id", track.Id), ("@num", NetworkTrackTable.ArtistNum(c, artist, track.Mbid)), ("@artist", artist), ("@title", title), ("@album", SyncGuard.Text(track.Album, 300)),
                ("@length", Math.Max(0, track.Length)), ("@version", track.Version), ("@styles", JsonSerializer.Serialize(NetworkTrackTable.ReadStyles(track.Styles).ToArray(),
                    RecommendationJson.Default.StringArray)), ("@copy", copy), ("@now", Now));
        }
    }

    // The tracks of the other device by their uids there: those of the library here they were matched with, or came as.
    private static Dictionary<string, long> TracksOf(SqliteConnection c, string peer, IEnumerable<string?> uids)
    {
        var found = new Dictionary<string, long>(StringComparer.Ordinal);
        foreach (var part in uids.OfType<string>().Distinct().Chunk(500))
        {
            var (list, parameters) = Sql.InList(part);
            foreach (var (there, id) in c.Query(
                $"""
                SELECT p.there, t.id FROM sync_pair p JOIN track t ON t.uid = p.uid AND t.state = 'active'
                WHERE p.peer = @peer AND p.kind = 'track' AND p.there IN {list} ORDER BY t.id DESC
                """, r => (r.GetString(0), r.GetInt64(1)), [.. parameters, ("@peer", peer)]))
                found[there] = id;
        }

        return found;
    }

    private static Dictionary<string, long> NetworkOf(SqliteConnection c, IEnumerable<string?> ids)
    {
        var found = new Dictionary<string, long>(StringComparer.Ordinal);
        foreach (var part in ids.OfType<string>().Distinct().Chunk(500))
        {
            var (list, parameters) = Sql.InList(part);
            foreach (var (id, number) in c.Query($"SELECT id, -num FROM network_track WHERE id IN {list}", r => (r.GetString(0), r.GetInt64(1)), parameters))
                found[id] = number;
        }

        return found;
    }

    private async Task<bool> PlaysAsync(string peer, string self, SyncGreeting mine, SyncNews news, long ahead)
    {
        // The journal there may have been cleared: then its numbers begin anew.
        if (news.Plays.Length == 0 && news.PlaysTo == mine.PlaysAfter && await writer.Database.ReadAsync(c => Came(c, peer).Count).ConfigureAwait(false) == 0)
            return false;
        return await writer.ExecuteAsync(c =>
        {
            // Those of before whose track has come since then.
            foreach (var (origin, at, track, json) in Came(c, peer))
            {
                if (JsonSerializer.Deserialize(json, SyncJson.Default.NewsPlay) is { } play && !IsHere(c, play))
                    Write(c, play, track);
                c.Execute("DELETE FROM sync_waiting WHERE origin = @o AND at = @at", ("@o", origin), ("@at", at));
            }

            var (tracks, network) = (TracksOf(c, peer, news.Plays.Select(p => p.Uid)), NetworkOf(c, news.Plays.Select(p => p.Net)));
            var waits = false;
            foreach (var told in news.Plays)
            {
                // One without an end would be taken for a listen that goes on here.
                if (told.Origin == self || told.Ended is null || !SyncGuard.IsUid(told.Origin) || IsHere(c, told))
                    continue;
                var play = told with { Started = told.Started - ahead, Ended = told.Ended - ahead };
                if (play.Uid is { } uid ? tracks.TryGetValue(uid, out var track) : network.TryGetValue(play.Net ?? "", out track))
                {
                    Write(c, play, track);
                }
                else if (play.Uid is { } away && SyncGuard.IsUid(away))
                {
                    waits = true;
                    c.Execute("INSERT OR IGNORE INTO sync_waiting (origin, at, peer, uid, play) VALUES (@o, @at, @p, @uid, @play)", ("@o", play.Origin), ("@at", play.At), ("@p", peer),
                        ("@uid", away), ("@play", JsonSerializer.Serialize(play, SyncJson.Default.NewsPlay)));
                }
            }

            if (news.PlaysTo >= 0)
                c.Execute("INSERT INTO sync_peer (id, plays) VALUES (@p, @to) ON CONFLICT (id) DO UPDATE SET plays = excluded.plays", ("@p", peer), ("@to", news.PlaysTo));
            return waits;
        }).ConfigureAwait(false);
    }

    private static bool IsHere(SqliteConnection c, NewsPlay play) =>
        c.Scalar<long>("SELECT EXISTS (SELECT 1 FROM sync_play WHERE origin = @o AND at = @at)", ("@o", play.Origin), ("@at", play.At)) != 0;

    private static List<(string Origin, long At, long Track, string Play)> Came(SqliteConnection c, string peer) => c.Query(
        """
        SELECT w.origin, w.at, max(t.id), w.play FROM sync_waiting w JOIN sync_pair p ON p.peer = w.peer AND p.kind = 'track' AND p.there = w.uid
        JOIN track t ON t.uid = p.uid AND t.state = 'active' WHERE w.peer = @p GROUP BY w.origin, w.at
        """, r => (r.GetString(0), r.GetInt64(1), r.GetInt64(2), r.GetString(3)), ("@p", peer));

    // The times are already those of the clock here.
    private void Write(SqliteConnection c, NewsPlay play, long track)
    {
        var isNetwork = NetworkTrackIds.IsNetwork(track);
        try
        {
            var id = c.Insert(
                """
                INSERT INTO play_event (track_id, network_track_id, recording_id, session_id, started_at_utc, tz_offset_min, ended_at_utc, duration_ms, played_ms, max_pos_ms,
                    end_reason, surface_type, initiated_by, route, signal_ignore, pause_reason, last_checkpoint_at_utc, counted, import_weight, outcome, signal_factor,
                    loved_skip, reaction_skip, excluded, rec_surface)
                VALUES (@track, @net, coalesce((SELECT recording_id FROM track WHERE id = @track), @number), @session, @started, @zone, @ended, @length, @played, @furthest,
                    @end, @surface, @by, @route, @ignore, @pause, coalesce(@ended, @started), @counted, @weight, @outcome, @factor, @loved, @reaction, @excluded, @list)
                """,
                ("@track", isNetwork ? null : track), ("@net", isNetwork ? play.Net : null), ("@number", track), ("@session", play.Session), ("@started", play.Started),
                ("@zone", play.Zone), ("@ended", play.Ended), ("@length", play.Length), ("@played", play.Played), ("@furthest", play.Furthest), ("@end", play.End),
                ("@surface", play.Surface), ("@by", play.ByUser ? "user" : "auto"), ("@route", play.Route), ("@ignore", play.Ignore), ("@pause", play.Pause),
                ("@counted", play.Counted), ("@weight", play.Weight), ("@outcome", play.Outcome), ("@factor", play.Factor), ("@loved", play.LovedSkip),
                ("@reaction", play.ReactionSkip), ("@excluded", play.Excluded), ("@list", play.List));
            c.Execute("INSERT INTO sync_play VALUES (@id, @origin, @at)", ("@id", id), ("@origin", play.Origin), ("@at", play.At));
        }
        catch (SqliteException exception) when (exception.SqliteErrorCode == 19)
        {
            // A newer version there writes something this one does not know: one listen less.
            logger.LogInformation("A listen of the other device was left out.");
            return;
        }

        if (play.Counted && !isNetwork)
            ListenStatsRepository.RecordCountedPlay(c, track, play.Ended ?? play.Started);
    }

    private async Task<bool> MixesAsync(string peer, string self, MixHead[] theirs, NewsMix[] mixes, bool isSettled)
    {
        var own = await writer.Database.ReadAsync(c => Heads(c, self)).ConfigureAwait(false);
        // The same run, and the owner has looked at it there.
        foreach (var head in theirs.Where(head => head.Seen && own.TryGetValue((head.List, head.Day), out var here) && here.Made == head.Made && !here.Seen))
            await editions.SeenAsync(head.List, head.Day).ConfigureAwait(false);

        var waits = false;
        foreach (var mix in mixes)
        {
            var head = mix.Head;
            if (!head.Ready || EditionCatalog.Find(head.List) is not { } list)
                continue;
            bool Wins(SqliteConnection c) => HeadOf(c, self, head.List, head.Day) is not { } here || head.Beats(here);
            if (!await writer.Database.ReadAsync(Wins).ConfigureAwait(false))
            {
                // It is told as long as this side does not refuse it: the greeting names the last two days alone.
                if (!own.ContainsKey((head.List, head.Day)))
                    _declined[head.Made] = 0;
                continue;
            }

            var drafts = await writer.Database.ReadAsync(c => Drafts(c, peer, list, mix, isSettled)).ConfigureAwait(false);
            if (drafts is null || !await editions.TakeAsync(list, head.Day, drafts, head.Made, head.Remade, head.Seen, Wins).ConfigureAwait(false))
            {
                waits = true;
                if (isSettled)
                    _declined[head.Made] = 0;
            }
        }

        return waits;
    }

    // Without some of its tracks a list is another one: it waits for them. When they never come it is taken without them, unless they are most of it.
    private static List<EditionDraft>? Drafts(SqliteConnection c, string peer, EditionList list, NewsMix mix, bool isSettled)
    {
        var rows = mix.Issues.SelectMany(issue => issue.Rows).ToList();
        var (tracks, network) = (TracksOf(c, peer, rows.Select(r => r.Uid).Concat(rows.Select(r => r.ReasonTrack))), NetworkOf(c, rows.Select(r => r.Net)));
        var drafts = new List<EditionDraft>();
        foreach (var issue in mix.Issues)
        {
            var (at, chosen) = (EditionSchedule.ParseMoment(issue.From), new List<DraftRow>());
            foreach (var row in issue.Rows)
            {
                var reason = Explanation.FromJson(row.Reason);
                if (reason is not null && row.ReasonTrack is { } named)
                    reason = reason with { TrackId = tracks.TryGetValue(named, out var about) ? about : null };
                if (row.Offer is { } json)
                {
                    if (JsonSerializer.Deserialize(json, RecommendationJson.Default.ReleaseOffer) is { } offer)
                        chosen.Add(new(new("", offer.Score, null, reason), 0, offer));
                    continue;
                }

                if (!(row.Uid is { } uid ? tracks.TryGetValue(uid, out var track) : network.TryGetValue(row.Net ?? "", out track)))
                {
                    if (!isSettled)
                        return null;
                    continue;
                }

                var score = row.Score is { } saved ? JsonSerializer.Deserialize(saved, RecommendationJson.Default.SavedScore) : null;
                chosen.Add(new(new(score?.Source ?? "", score?.Score ?? 0, score?.Parts, reason, track),
                    NetworkTrackIds.IsNetwork(track) ? track : c.Scalar<long>("SELECT recording_id FROM track WHERE id = @id", ("@id", track))));
            }

            if (chosen.Count * 2 < issue.Rows.Length)
                return null;
            drafts.Add(new(list, issue.Slot, DateOnly.FromDateTime(at), chosen)
            {
                Hour = at.Hour, Hint = Enum.TryParse<EditionHint>(issue.Hint, out var hint) ? hint : null, Subtitle = issue.Subtitle, ColdStart = issue.ColdStart,
                FirstBySound = issue.First, Family = GenreFamilies.Parse(issue.Family), Provisional = mix.Head.Provisional,
                Facet = issue is { Model: { } model, Center: { } center } ? (model, Analysis.Sound.SoundMath.Unpack(center)) : null,
                Artists = [.. issue.Artists.Select(name => c.Scalar<long?>("SELECT id FROM artist WHERE name = @name AND kind = 'normal' ORDER BY id LIMIT 1", ("@name", name)))
                    .OfType<long>()],
            });
        }

        return drafts;
    }

    private async Task SettingsAsync(string peer, NewsSetting[] told, Func<long, long> here)
    {
        var shared = told.Where(s => SharedSettings.Contains(s.Key)).ToList();
        var known = await writer.Database.ReadAsync(c => c.Query("SELECT key, at FROM sync_heard WHERE peer = @p AND key GLOB 'setting:*'",
            r => (Key: r.GetString(0), At: r.GetInt64(1)), ("@p", peer)).ToHashSet()).ConfigureAwait(false);
        shared.RemoveAll(s => known.Contains(("setting:" + s.Key, s.At)));
        if (shared.Count == 0)
            return;
        foreach (var setting in shared)
            await settings.TakeAsync(setting.Key, SettingsKeys.Normalize(setting.Key, setting.Value), here(setting.At)).ConfigureAwait(false);
        await writer.ExecuteAsync(c => shared.ForEach(s => IsNews(c, peer, "setting:" + s.Key, s.At, gone: false))).ConfigureAwait(false);
    }

    /// <summary>
    /// Tells whether a device says something else about a setting or a subscription than the last time, and remembers it. The time is by its own
    /// clock: what it has said before is over, however the difference of the clocks is measured now.
    /// </summary>
    /// <param name="c">
    /// The database, inside of a write.
    /// </param>
    /// <param name="peer">
    /// The device.
    /// </param>
    /// <param name="key">
    /// What it is about.
    /// </param>
    /// <param name="at">
    /// The time as it was told.
    /// </param>
    /// <param name="gone">
    /// Whether it is the end of a subscription.
    /// </param>
    /// <returns>
    /// Whether it is new.
    /// </returns>
    internal static bool IsNews(SqliteConnection c, string peer, string key, long at, bool gone) => c.Query(
        """
        INSERT INTO sync_heard (peer, key, at, gone) VALUES (@p, @k, @at, @gone)
        ON CONFLICT (peer, key) DO UPDATE SET at = excluded.at, gone = excluded.gone WHERE at <> excluded.at OR gone <> excluded.gone RETURNING at
        """, r => r.GetInt64(0), ("@p", peer), ("@k", key), ("@at", at), ("@gone", gone)).Count > 0;

    private async Task PodcastsAsync(string peer, SyncNews news, Func<long, long> here)
    {
        await podcasts.TakeShowsAsync(peer, news.Podcasts, here).ConfigureAwait(false);
        await podcasts.TakeProgressAsync([.. news.Episodes.Select(e => e with { At = here(e.At) })]).ConfigureAwait(false);
        if (news.EpisodesTo is { Length: > 0 and < 200 } to)
        {
            await writer.ExecuteAsync(c => c.Execute("INSERT INTO sync_peer (id, progress) VALUES (@p, @to) ON CONFLICT (id) DO UPDATE SET progress = excluded.progress",
                ("@p", peer), ("@to", to))).ConfigureAwait(false);
        }
    }

    private static PlaybackSnapshot? QueueOf(SqliteConnection c, string peer, NewsPlayback playback)
    {
        var (tracks, network) = (TracksOf(c, peer, playback.Entries.Select(e => e.Uid)), NetworkOf(c, playback.Entries.Select(e => e.Net)));
        long? Track(NewsEntry entry) => (entry.Uid is { } uid ? tracks.TryGetValue(uid, out var id) : network.TryGetValue(entry.Net ?? "", out id)) ? id : null;
        if (playback.Current < 0 || playback.Current >= playback.Entries.Length || Track(playback.Entries[playback.Current]) is null)
            return null;
        var source = playback.SourceType is { } type ? new QueueSource(type, SourceHere(c, peer, type, playback.SourceId, tracks), playback.SourceTitle) : null;
        var entries = new List<QueueEntry>();
        var current = 0;
        for (var i = 0; i < playback.Entries.Length; i++)
        {
            if (Track(playback.Entries[i]) is not { } track)
                continue;
            if (i == playback.Current)
                current = entries.Count;
            var entry = playback.Entries[i];
            entries.Add(new(entries.Count + 1, track, Enum.IsDefined((QueuePart)entry.Part) ? (QueuePart)entry.Part : QueuePart.Source, entry.SourceIndex,
                new(entry.Surface, entry.OfSource ? source?.Id : null, entry.ByUser ? PlaybackInitiator.User : PlaybackInitiator.Auto)));
        }

        return new(new PlaybackQueue
        {
            Entries = [.. entries], CurrentIndex = current, LastEntryId = entries.Count, Shuffle = playback.Shuffle, ShuffleSeed = playback.Seed,
            Repeat = Enum.IsDefined((RepeatMode)playback.Repeat) ? (RepeatMode)playback.Repeat : RepeatMode.Off, Autoplay = playback.Autoplay,
            StopAfterCurrent = playback.Stops, Source = source,
        }, Math.Max(0, playback.Position), playback.Ended);
    }

    private static string? SourceHere(SqliteConnection c, string peer, string type, string? id, Dictionary<string, long> tracks) => type switch
    {
        PlaybackSurfaces.Playlist => c.Scalar<string?>(
            "SELECT CAST(l.id AS TEXT) FROM playlist l WHERE l.uid = coalesce((SELECT uid FROM sync_pair WHERE peer = @p AND kind = 'playlist' AND there = @id), @id)", ("@p", peer), ("@id", id)),
        Recommendations.RecommendationSurfaces.Radio when id?.StartsWith("track:", StringComparison.Ordinal) == true =>
            (tracks.TryGetValue(id[6..], out var known) || TracksOf(c, peer, [id[6..]]).TryGetValue(id[6..], out known)) ? $"track:{known}" : null,
        Recommendations.RecommendationSurfaces.MyRadio => id,
        _ when id is not null && EditionCatalog.Find(type) is not null =>
            c.Scalar<string?>("SELECT 'issue:' || id FROM generated_issue WHERE generator = @list AND 'issue:' || issue_date || '/' || slot = @id ORDER BY id DESC LIMIT 1", ("@list", type), ("@id", id)),
        _ => null,
    };

    /// <summary>
    /// When something was played here last.
    /// </summary>
    /// <returns>
    /// The moment, or 0 without a queue.
    /// </returns>
    internal Task<long> UsedAtAsync() => writer.Database.ReadAsync(PlayedAt);

    private static long PlayedAt(SqliteConnection c) => c.Scalar<long?>("SELECT updated_at FROM playback_state WHERE id = 1 AND current_entry_id IS NOT NULL") ?? 0;

    /// <summary>
    /// Writes down that the queue here is the one that was used on the other device at a moment.
    /// </summary>
    /// <param name="at">
    /// The moment.
    /// </param>
    /// <returns>
    /// A task that ends when it is written.
    /// </returns>
    internal Task UsedAtAsync(long at) => writer.ExecuteAsync(c => c.Execute("UPDATE playback_state SET updated_at = @at WHERE id = 1", ("@at", at)));
}
