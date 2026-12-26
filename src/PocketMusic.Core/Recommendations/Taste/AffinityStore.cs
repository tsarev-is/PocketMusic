using System.Globalization;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Recommendations.Explanations;
using PocketMusic.Core.Recommendations.Signals;
using PocketMusic.Core.Search.Text;

namespace PocketMusic.Core.Recommendations.Taste;

/// <summary>
/// Keeps the decayed signals of every recording in <c>affinity_cache</c> and builds the <see cref="TasteProfile"/> from them. Only the
/// recordings whose signals changed (<c>affinity_dirty</c>, filled by triggers) are computed again; the nightly run computes all.
/// </summary>
public sealed class AffinityStore(LibraryDbWriter writer, TimeProvider clock, ILogger<AffinityStore> logger)
{
    private const int AllAtOnce = 500;

    /// <summary>
    /// Artists above the neutral prior with music on the phone and a representative local cover, without the excluded ones.
    /// </summary>
    /// <returns>
    /// Up to twelve playable artists in descending affinity order.
    /// </returns>
    public async Task<IReadOnlyList<RadioArtist>> RadioArtistsAsync()
    {
        var taste = await LoadAsync().ConfigureAwait(false);
        var ranked = taste.Artists.Where(id => taste.Artist(id).Value > Affinity.Neutral.Value)
            .OrderByDescending(id => taste.Artist(id).Value).ThenBy(id => id).ToArray();
        if (ranked.Length == 0) return [];

        var ids = JsonSerializer.Serialize(ranked, RecommendationJson.Default.Int64Array);
        return await writer.Database.ReadAsync<IReadOnlyList<RadioArtist>>(c => c.Query(
            $"""
            WITH ranked_tracks AS (
                SELECT j.key AS rank, a.id, a.name, {Sql.HomeCover} AS cover,
                    row_number() OVER (PARTITION BY a.id ORDER BY {Sql.HomeCover} IS NULL, t.added_at DESC, t.id DESC) AS choice
                FROM json_each(@artists) j CROSS JOIN artist a ON a.id = j.value
                JOIN recording_artist ra ON ra.artist_id = a.id JOIN v_track_visible t ON t.recording_id = ra.recording_id
                JOIN v_track_playable_file p ON p.track_id = t.id JOIN file f ON f.id = p.file_id
                LEFT JOIN release r ON r.id = t.release_id
                WHERE a.id NOT IN (SELECT target_id FROM feedback WHERE target_type = 'artist' AND kind = 'never')
            )
            SELECT id, name, cover FROM ranked_tracks WHERE choice = 1 ORDER BY rank LIMIT 12
            """, r => new RadioArtist(r.GetInt64(0), r.GetString(1), r.GetInt64OrNull(2)), ("@artists", ids))).ConfigureAwait(false);
    }

    private static readonly double DayMs = TimeSpan.FromDays(1).TotalMilliseconds;

    /// <summary>
    /// The taste of the owner now. Reads only the phone; never asks the network.
    /// </summary>
    /// <param name="cancellationToken">
    /// Cancels the reading.
    /// </param>
    /// <returns>
    /// The profile.
    /// </returns>
    public async Task<TasteProfile> LoadAsync(CancellationToken cancellationToken = default)
    {
        var now = await RefreshAsync(cancellationToken).ConfigureAwait(false);
        return await writer.Database.ReadAsync(c => Read(c, now), cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Brings the saved taste up to date, for whoever reads it after that with <see cref="Read"/>.
    /// </summary>
    /// <param name="cancellationToken">
    /// Cancels the work.
    /// </param>
    /// <returns>
    /// The moment to read it as of, Unix milliseconds.
    /// </returns>
    internal async Task<long> RefreshAsync(CancellationToken cancellationToken)
    {
        await writer.Ready.WaitAsync(cancellationToken).ConfigureAwait(false);
        var now = clock.GetUtcNow().ToUnixTimeMilliseconds();
        if (await writer.Database.ReadAsync(HasWork, cancellationToken).ConfigureAwait(false))
        {
            await writer.ExecuteAsync(c => Refresh(c, now), cancellationToken).ConfigureAwait(false);
        }

        return now;
    }

    /// <summary>
    /// Computes the cache from the journal again, without trusting any row of it.
    /// </summary>
    /// <param name="cancellationToken">
    /// Cancels while waiting for the writer.
    /// </param>
    /// <returns>
    /// A task that completes with the cache written.
    /// </returns>
    public Task RebuildAsync(CancellationToken cancellationToken = default) => RebuildAsync(reset: false, cancellationToken);

    /// <summary>
    /// «Сбросить профиль»: what was said up to now no longer counts.
    /// </summary>
    /// <param name="cancellationToken">
    /// Gives up; nothing is reset then.
    /// </param>
    /// <returns>
    /// A task that completes with the profile computed again.
    /// </returns>
    internal Task ResetAsync(CancellationToken cancellationToken = default) => RebuildAsync(reset: true, cancellationToken);

    private async Task RebuildAsync(bool reset, CancellationToken cancellationToken)
    {
        await writer.Ready.WaitAsync(cancellationToken).ConfigureAwait(false);
        var now = clock.GetUtcNow().ToUnixTimeMilliseconds();
        var started = clock.GetTimestamp();
        var rows = await writer.ExecuteAsync(c =>
        {
            ListenOutcomes.Backfill(c);
            if (reset)
            {
                // The neighbours in the owner's own sessions are found again by whoever reads the graph next, also if the process ends here.
                c.Execute("INSERT OR REPLACE INTO taste_state VALUES ('reset_at', @now)", ("@now", now));
                c.Execute("INSERT INTO graph_stale VALUES (1, 1) ON CONFLICT (id) DO UPDATE SET version = version + 1");
                Facets.FacetStore.Forget(c);
            }

            c.Execute("DELETE FROM affinity_cache");
            c.Execute("DELETE FROM affinity_dirty");
            return Write(c, TasteEvents.Read(c, ResetAt(c)), now);
        }, cancellationToken).ConfigureAwait(false);
        logger.LogInformation("The affinity cache was computed: {Rows} rows in {Milliseconds:F0} ms.", rows, clock.GetElapsedTime(started).TotalMilliseconds);
    }

    /// <summary>
    /// When the owner reset the profile.
    /// </summary>
    /// <param name="connection">
    /// The library.
    /// </param>
    /// <returns>
    /// Unix milliseconds, or 0.
    /// </returns>
    internal static long ResetAt(SqliteConnection connection) =>
        connection.Scalar<long?>("SELECT value FROM taste_state WHERE key = 'reset_at'") ?? 0;

    /// <summary>
    /// Whether the owner loves a recording: the affinity is high, and a signal of the recording itself says so. A track that was never
    /// heard is not loved only because its artist is.
    /// </summary>
    /// <param name="connection">
    /// The library.
    /// </param>
    /// <param name="recordingId">
    /// The recording.
    /// </param>
    /// <param name="nowUtc">
    /// The moment.
    /// </param>
    /// <returns>
    /// <see langword="true"/> when it is loved.
    /// </returns>
    internal static bool IsLoved(SqliteConnection connection, long recordingId, long nowUtc)
    {
        var id = recordingId.ToString(CultureInfo.InvariantCulture);
        var related = $"SELECT recording_id FROM recording_artist WHERE artist_id IN (SELECT artist_id FROM recording_artist WHERE recording_id = {id}) UNION SELECT {id}";
        var sums = TasteProfile.Sum(TasteEvents.Read(connection, ResetAt(connection), related), nowUtc);
        if (sums.GetValueOrDefault(recordingId).Shared.Positive < 0.5)
        {
            return false;
        }

        var links = ReadLinks(connection, related);
        var profile = new TasteProfile(nowUtc, sums, links, []);
        return profile.Track(recordingId, MainArtists(links, recordingId)).Value > TasteTuning.LovedAffinity;
    }

    internal static IReadOnlyList<long> MainArtists(IReadOnlyDictionary<long, RecordingLinks> links, long recordingId) =>
        links.TryGetValue(recordingId, out var found) ? found.Artists.Where(a => a.Share >= 1).Select(a => a.Artist).ToArray() : [];

    internal static Dictionary<long, RecordingLinks> ReadLinks(SqliteConnection connection, string? recordings = null)
    {
        string Among(string column) => recordings is null ? "1" : $"{column} IN ({recordings})";
        var guest = TasteTuning.GuestShare;
        var artists = connection.Query(
            $"SELECT ra.recording_id, ra.artist_id, ra.role = 'primary' FROM recording_artist ra JOIN artist a ON a.id = ra.artist_id WHERE a.kind = 'normal' AND {Among("ra.recording_id")} ORDER BY ra.recording_id, ra.position",
            r => (Recording: r.GetInt64(0), Artist: r.GetInt64(1), Share: r.GetBoolean(2) ? 1 : guest)).ToLookup(r => r.Recording, r => (r.Artist, r.Share));
        var releases = connection.Query(
            $"SELECT DISTINCT recording_id, release_id FROM track WHERE release_id IS NOT NULL AND {Among("recording_id")}",
            r => (Recording: r.GetInt64(0), Release: r.GetInt64(1))).ToLookup(r => r.Recording, r => r.Release);
        var styles = connection.Query(
            $"SELECT DISTINCT t.recording_id, g.genre FROM track_genre g JOIN track t ON t.id = g.track_id WHERE {Among("t.recording_id")}",
            r => (Recording: r.GetInt64(0), Style: r.GetString(1)));
        var keys = styles.Select(s => s.Style).Distinct(StringComparer.Ordinal).ToDictionary(s => s, s => TextNormalizer.Normalize(s), StringComparer.Ordinal);
        var byRecording = styles.ToLookup(r => r.Recording, r => keys[r.Style]);
        var result = artists.Select(g => g.Key).Concat(releases.Select(g => g.Key)).Concat(byRecording.Select(g => g.Key)).Distinct()
            .ToDictionary(id => id, id => new RecordingLinks(
                artists[id].GroupBy(a => a.Artist).Select(g => (g.Key, g.Max(a => a.Share))).ToArray(),
                releases[id].ToArray(),
                byRecording[id].Where(s => s.Length > 0).Distinct(StringComparer.Ordinal).ToArray()));

        // What was played outside the collection tells the taste like everything else.
        foreach (var (number, links) in NetworkTracks.NetworkTrackTable.Links(connection, recordings))
        {
            result[number] = links;
        }

        return result;
    }

    internal static void Invalidate(SqliteConnection connection)
    {
        using var transaction = connection.BeginTransaction();
        connection.Execute($"""
            DELETE FROM affinity_cache;
            INSERT OR IGNORE INTO affinity_dirty SELECT DISTINCT recording_id FROM play_event;
            INSERT OR IGNORE INTO affinity_dirty SELECT target_id FROM feedback WHERE target_type = 'recording' AND kind = 'like';
            INSERT OR IGNORE INTO affinity_dirty SELECT target_id FROM taste_signal WHERE target_type IN {NetworkTracks.NetworkTrackTable.TrackSignals};
            INSERT OR IGNORE INTO affinity_dirty SELECT t.recording_id FROM playlist_item i JOIN track t ON t.id = i.track_id;
            INSERT OR IGNORE INTO affinity_dirty SELECT recording_id FROM track WHERE state <> 'active';
            INSERT INTO graph_stale VALUES (1, 1) ON CONFLICT (id) DO UPDATE SET version = version + 1;
            """);
        transaction.Commit();
    }

    private static bool HasWork(SqliteConnection connection) => connection.Scalar<long>(
        """
        SELECT EXISTS (SELECT 1 FROM affinity_dirty)
            OR EXISTS (SELECT 1 FROM play_event WHERE outcome IS NULL AND ended_at_utc IS NOT NULL
                AND surface_type <> 'import' AND import_weight IS NULL)
        """) != 0;

    private static void Refresh(SqliteConnection connection, long now)
    {
        ListenOutcomes.Backfill(connection);
        var dirty = connection.Scalar<long>("SELECT count(*) FROM affinity_dirty");
        const string changed = "SELECT recording_id FROM affinity_dirty";
        var signals = TasteEvents.Read(connection, ResetAt(connection), dirty <= AllAtOnce ? changed : null);
        if (dirty > AllAtOnce)
        {
            var ids = connection.Query(changed, r => r.GetInt64(0)).ToHashSet();
            signals = signals.Where(s => ids.Contains(s.RecordingId)).ToList();
        }

        connection.Execute($"DELETE FROM affinity_cache WHERE recording_id IN ({changed})");
        Write(connection, signals, now);
        connection.Execute("DELETE FROM affinity_dirty");
    }

    private static int Write(SqliteConnection connection, IEnumerable<TasteEvent> signals, long now)
    {
        var sums = new Dictionary<(long Recording, double HalfLife, bool Own), TasteSum>();
        foreach (var signal in signals)
        {
            var weight = TasteTuning.Of(signal.Kind);
            if (weight.ShortTermOnly)
            {
                continue;
            }

            ref var sum = ref System.Runtime.InteropServices.CollectionsMarshal.GetValueRefOrAddDefault(
                sums, (signal.RecordingId, weight.HalfLifeDays, weight.Own), out _);
            sum.Add(weight.Reward, weight.Weight * signal.Factor * TasteSum.Decay((now - signal.AtUtc) / DayMs, weight.HalfLifeDays));
        }

        using var insert = connection.CreateCommand();
        insert.CommandText = "INSERT INTO affinity_cache VALUES ($r, $h, $o, $p, $n, $at)";
        var recording = insert.Parameters.Add("$r", SqliteType.Integer);
        var halfLife = insert.Parameters.Add("$h", SqliteType.Real);
        var own = insert.Parameters.Add("$o", SqliteType.Integer);
        var positive = insert.Parameters.Add("$p", SqliteType.Real);
        var negative = insert.Parameters.Add("$n", SqliteType.Real);
        insert.Parameters.AddWithValue("$at", now);
        insert.Prepare();
        foreach (var (key, sum) in sums)
        {
            recording.Value = key.Recording;
            halfLife.Value = key.HalfLife;
            own.Value = key.Own ? 1 : 0;
            positive.Value = sum.Positive;
            negative.Value = sum.Negative;
            insert.ExecuteNonQuery();
        }

        return sums.Count;
    }

    internal static TasteProfile Read(SqliteConnection connection, long now)
    {
        var recordings = new Dictionary<long, RecordingSums>();
        foreach (var row in connection.Query(
            "SELECT recording_id, half_life_days, own, positive, negative, as_of FROM affinity_cache",
            r => (Recording: r.GetInt64(0), HalfLife: r.GetDouble(1), Own: r.GetBoolean(2), Positive: r.GetDouble(3), Negative: r.GetDouble(4), AsOf: r.GetInt64(5))))
        {
            var decay = TasteSum.Decay((now - row.AsOf) / DayMs, row.HalfLife);
            ref var sums = ref System.Runtime.InteropServices.CollectionsMarshal.GetValueRefOrAddDefault(recordings, row.Recording, out _);
            ref var sum = ref (row.Own ? ref sums.Own : ref sums.Shared);
            sum.Positive += row.Positive * decay;
            sum.Negative += row.Negative * decay;
        }

        var reset = ResetAt(connection);
        var recent = TasteEvents.Read(connection, reset, since: now - (long)TasteTuning.ShortWindow.TotalMilliseconds);
        return new TasteProfile(now, recordings, ReadLinks(connection), recent, ReadArtistSignals(connection, reset), ReadStyleSignals(connection, reset));
    }

    internal static List<(long Artist, TasteSignalKind Kind, long AtUtc)> ReadArtistSignals(SqliteConnection connection, long reset) => connection.Query(
        // What was said about a joint credit before its artists were told apart is said about each of them.
        """
        SELECT coalesce(p.artist_id, s.target_id), s.kind, s.created_at_utc FROM taste_signal s LEFT JOIN credit_part p ON p.credit_id = s.target_id AND s.target_type = 'artist'
        WHERE s.target_type IN ('artist', 'network_artist') AND s.created_at_utc >= @reset
        """,
        r => (r.GetInt64(0), Related(r.GetString(1)), r.GetInt64(2)), ("@reset", reset));

    internal static List<(string Style, TasteSignalKind Kind, long AtUtc)> ReadStyleSignals(SqliteConnection connection, long reset) => connection.Query(
        "SELECT style_key, kind, created_at_utc FROM taste_signal WHERE target_type = 'style' AND created_at_utc >= @reset",
        r => (r.GetString(0), Related(r.GetString(1)), r.GetInt64(2)), ("@reset", reset));

    private static TasteSignalKind Related(string kind) => kind == "more_like" ? TasteSignalKind.MoreLike : TasteSignalKind.LessLikeRelated;
}

/// <summary>
/// A seed of the artist radio shelf.
/// </summary>
/// <param name="Id">
/// The local artist ID.
/// </param>
/// <param name="Name">
/// The display name.
/// </param>
/// <param name="ArtworkId">
/// The selected cover, if available.
/// </param>
public sealed record RadioArtist(long Id, string Name, long? ArtworkId);
