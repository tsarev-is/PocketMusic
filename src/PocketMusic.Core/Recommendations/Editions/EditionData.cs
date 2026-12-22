using Microsoft.Data.Sqlite;
using PocketMusic.Core.Acquisition.Follow;
using PocketMusic.Core.Analysis.Sound;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Recommendations.Control;
using PocketMusic.Core.Recommendations.Graph;
using PocketMusic.Core.Recommendations.Ranking;
using PocketMusic.Core.Recommendations.Taste;

namespace PocketMusic.Core.Recommendations.Editions;

/// <summary>
/// The counted listens of a recording.
/// </summary>
/// <param name="Count">
/// All of them.
/// </param>
/// <param name="LastUtc">
/// The last one, Unix milliseconds.
/// </param>
/// <param name="Month">
/// Those of the last 30 days.
/// </param>
/// <param name="MonthWeight">
/// The same, where a listen of ten days ago weighs half.
/// </param>
/// <param name="Old">
/// Those of more than three months ago.
/// </param>
internal readonly record struct ListenCount(int Count, long LastUtc, int Month, double MonthWeight, int Old);

/// <summary>
/// A listen at some hour of some day, by the clock of the place where it happened.
/// </summary>
/// <param name="RecordingId">
/// The recording.
/// </param>
/// <param name="Local">
/// When it began.
/// </param>
/// <param name="PlayedMs">
/// How long it sounded.
/// </param>
internal readonly record struct TimedListen(long RecordingId, DateTime Local, long PlayedMs)
{
    internal bool Weekend => IsWeekend(Local.DayOfWeek);

    internal static bool IsWeekend(DayOfWeek day) => day is DayOfWeek.Saturday or DayOfWeek.Sunday;
}

/// <summary>
/// A new release the radar may show.
/// </summary>
/// <param name="Group">
/// The release group of MusicBrainz.
/// </param>
/// <param name="Artist">
/// The artist.
/// </param>
/// <param name="ArtistMbid">
/// The artist of MusicBrainz.
/// </param>
/// <param name="ArtistId">
/// The artist of the library, if it is there.
/// </param>
/// <param name="Title">
/// The release.
/// </param>
/// <param name="Date">
/// The first release date.
/// </param>
/// <param name="Followed">
/// A subscription found it; otherwise the common feed.
/// </param>
internal sealed record NewRelease(string Group, string Artist, string? ArtistMbid, long? ArtistId, string Title, string? Date, bool Followed);

/// <summary>
/// Everything the generators of the editions read, as of one moment. Only the database of the phone is read.
/// </summary>
internal sealed class EditionData
{
    /// <summary>
    /// Fewer listens than this do not tell the taste yet.
    /// </summary>
    internal const int ColdStartListens = 200;

    private const int TasteDays = 28;
    private const int OfferedDays = 28;
    private const double MonthHalfLifeDays = 10;
    private const int MoodDays = 7;
    private const int SlotDays = 56;

    // After how many days the trace a mix leaves on its tracks falls to 1/e.
    private const double ShownDays = 4;

    internal static readonly double DayMs = TimeSpan.FromDays(1).TotalMilliseconds;

    internal required long NowUtc { get; init; }

    internal required DateOnly Today { get; init; }

    internal required RankingData Ranking { get; init; }

    internal required TasteProfile Profile { get; init; }

    /// <summary>
    /// The taste of the last 28 days: the listens and the answers about tracks, artists and styles. Days that said nothing give no opinion.
    /// </summary>
    internal required TasteProfile Lately { get; init; }

    internal required ArtistGraph Graph { get; init; }

    internal required RecommendationPreferences Preferences { get; init; }

    internal required IReadOnlyDictionary<long, ListenCount> Listens { get; init; }

    /// <summary>
    /// «Новое из сети» lets the mixes take tracks from outside the collection.
    /// </summary>
    internal bool NetworkTracks { get; init; }

    internal required IReadOnlySet<long> Liked { get; init; }

    internal required IReadOnlyDictionary<long, long> AddedAt { get; init; }

    internal required IReadOnlyDictionary<long, string> ReleaseTitles { get; init; }

    internal required double TotalListens { get; init; }

    internal required long? FirstListenUtc { get; init; }

    internal required IReadOnlyList<NewRelease> NewReleases { get; init; }

    /// <summary>
    /// The keys of the offers the owner answered with «Не интересно», in whatever list.
    /// </summary>
    internal required IReadOnlySet<string> RefusedOffers { get; init; }

    /// <summary>
    /// How the recordings sound; nothing before the first of them was heard by the models.
    /// </summary>
    internal required IReadOnlyDictionary<long, SoundTraits> Sound { get; init; }

    /// <summary>
    /// How the music of the last 28 days sounds, or <see langword="null"/> without a description of any of it.
    /// </summary>
    internal required SoundTaste? SoundTaste { get; init; }

    /// <summary>
    /// How long each recording sounded in the last seven days, in milliseconds.
    /// </summary>
    internal required IReadOnlyDictionary<long, double> Week { get; init; }

    /// <summary>
    /// The listens of the last eight weeks.
    /// </summary>
    internal required IReadOnlyList<TimedListen> Timed { get; init; }

    internal bool ColdStart => TotalListens < ColdStartListens;

    /// <summary>
    /// The family of every recording of the collection (<see cref="GenreFamilies"/>).
    /// </summary>
    internal IReadOnlyDictionary<long, GenreFamily> Families { get; init; } = new Dictionary<long, GenreFamily>();

    /// <summary>
    /// The styles the active model heard in every recording it analysed.
    /// </summary>
    internal IReadOnlyDictionary<long, IReadOnlyList<Analysis.Sound.SoundStyle>> HeardStyles { get; init; } = new Dictionary<long, IReadOnlyList<Analysis.Sound.SoundStyle>>();

    private Dictionary<string, Dictionary<GenreFamily, double>>? _artistFamilies;

    private readonly Dictionary<long, GenreFamily> _networkFamilies = [];

    /// <summary>
    /// The family of a track: of its recording for a track of the collection; for a track outside it, of the styles the model heard in its fragment, then
    /// of the neighbours of its artist in the collection, then of the styles the search gave it.
    /// </summary>
    /// <param name="track">
    /// The track.
    /// </param>
    /// <returns>
    /// The family, <see cref="GenreFamily.Unknown"/> when nothing tells it.
    /// </returns>
    internal GenreFamily FamilyOf(TrackCandidate track)
    {
        if (!track.Network || track.ArtistIds.Count == 0)
        {
            return Families.GetValueOrDefault(track.RecordingId);
        }

        // What the model heard in the track itself tells more than the artist's neighbours: an artist of rap may have made one dubstep track.
        if (track.Sound?.Styles is { Count: > 0 } heard && GenreFamilies.OfRecording([], heard) is { } own && own != GenreFamily.Unknown)
        {
            return own;
        }

        var artist = track.ArtistIds[0];
        if (!_networkFamilies.TryGetValue(artist, out var family))
        {
            _artistFamilies ??= GenreFamilies.OfArtists(Ranking.Pool, Families, Ranking.Nodes);
            _networkFamilies[artist] = family = GenreFamilies.OfNeighbours(Graph,
                Ranking.NetworkNodes.GetValueOrDefault(artist) ?? Ranking.Nodes.GetValueOrDefault(artist), _artistFamilies);
        }

        return family != GenreFamily.Unknown ? family : GenreFamilies.OfRecording(track.Styles, null) ?? GenreFamily.Unknown;
    }

    /// <summary>
    /// Reads everything.
    /// </summary>
    /// <param name="connection">
    /// The library.
    /// </param>
    /// <param name="now">
    /// The moment, Unix milliseconds.
    /// </param>
    /// <param name="offset">
    /// The time zone of the phone.
    /// </param>
    /// <param name="profile">
    /// The taste.
    /// </param>
    /// <param name="graph">
    /// The graph of artists.
    /// </param>
    /// <param name="preferences">
    /// The settings «Рекомендации».
    /// </param>
    /// <param name="networkTracks">
    /// Whether the mixes may take tracks from outside the collection.
    /// </param>
    /// <param name="hasModel">
    /// Whether a sound model is on the phone. The descriptions outlive a deleted model, but the lists do not follow the sound without one.
    /// </param>
    /// <returns>
    /// The data.
    /// </returns>
    internal static EditionData Read(SqliteConnection connection, long now, TimeSpan offset, TasteProfile profile, ArtistGraph graph, RecommendationPreferences preferences, bool hasModel, bool networkTracks = false)
    {
        var ranking = RankingData.Read(connection, now, offset);
        var reset = AffinityStore.ResetAt(connection);
        var events = TasteEvents.Read(connection, reset, since: now - (long)(TasteDays * DayMs));
        var since = now - (long)(TasteDays * DayMs);
        var today = DateOnly.FromDateTime(DateTimeOffset.FromUnixTimeMilliseconds(now).ToOffset(offset).DateTime);
        var listens = ReadListens(connection, now);
        var sound = hasModel ? SoundStore.ReadTraits(connection).Traits : new Dictionary<long, SoundTraits>();
        var (families, heard) = GenreFamilies.Read(connection, ranking.Pool, ranking.Sounds);
        return new EditionData
        {
            NowUtc = now,
            Today = today,
            Ranking = ranking,
            Profile = profile,
            Lately = new TasteProfile(now, TasteProfile.Sum(events, now), AffinityStore.ReadLinks(connection), [],
                AffinityStore.ReadArtistSignals(connection, reset).Where(s => s.AtUtc >= since), AffinityStore.ReadStyleSignals(connection, reset).Where(s => s.AtUtc >= since)),
            Graph = graph,
            Preferences = preferences,
            NetworkTracks = networkTracks,
            Listens = listens,
            Liked = connection.Query("SELECT target_id FROM feedback WHERE target_type = 'recording' AND kind = 'like'", r => r.GetInt64(0)).ToHashSet(),
            AddedAt = connection.Query("SELECT id, added_at FROM track WHERE state = 'active'", r => (Id: r.GetInt64(0), At: r.GetInt64OrNull(1) ?? 0)).ToDictionary(t => t.Id, t => t.At),
            ReleaseTitles = connection.Query("SELECT id, title FROM release", r => (r.GetInt64(0), r.GetString(1))).ToDictionary(r => r.Item1, r => r.Item2),
            TotalListens = TasteEvents.CompletedListens(connection, now),
            FirstListenUtc = connection.Scalar<long?>("SELECT min(started_at_utc) FROM play_event WHERE counted = 1 OR surface_type = 'import'"),
            NewReleases = ReadNewReleases(connection, today),
            Sound = sound,
            SoundTaste = SoundTaste.Read(connection, sound, now),
            Week = ReadWeek(connection, now),
            Timed = ReadTimed(connection, now),
            RefusedOffers = connection.Query("SELECT key FROM release_offer WHERE status = 'dismissed'", r => r.GetString(0)).ToHashSet(StringComparer.Ordinal),
            Families = families,
            HeardStyles = heard,
        };
    }

    /// <summary>
    /// What one edition may choose from: the filters of every surface, without the rest of four hours, which is over by the morning.
    /// </summary>
    /// <param name="without">
    /// Recordings that are left out together with their copies.
    /// </param>
    /// <param name="rested">
    /// Whether what sounded in the last four hours is left out too: for a list that comes out by day.
    /// </param>
    /// <returns>
    /// The candidates.
    /// </returns>
    internal List<TrackCandidate> Pool(IReadOnlySet<long>? without = null, bool rested = false) => Pool(Ranking.Pool, without, rested);

    /// <summary>
    /// What a mix may take from outside the collection: nothing at 0 % of the new or with «Новое из сети» switched off. A track the collection has
    /// under another number is none.
    /// </summary>
    /// <returns>
    /// The candidates.
    /// </returns>
    internal IReadOnlyList<TrackCandidate> NetworkPool() => !NetworkTracks || Preferences.Novelty <= 0 || Ranking.Network.Count == 0 ? []
        : Pool([.. Ranking.Pool, .. Ranking.Network], null, false).Where(t => t.Network).ToArray();

    private List<TrackCandidate> Pool(IReadOnlyList<TrackCandidate> tracks, IReadOnlySet<long>? without, bool rested)
    {
        var pool = rested ? tracks.ToArray() : tracks.Select(t => t with { LastStartedUtc = null }).ToArray();
        var except = without is null ? null : pool.Where(t => without.Contains(t.RecordingId)).Select(t => t.TrackId).ToHashSet();
        return RecommendationFilter.Apply(pool, Ranking.Never, Preferences, NowUtc, out _, except: except);
    }

    /// <summary>
    /// The recordings with at least one counted listen.
    /// </summary>
    internal IReadOnlySet<long> Heard => _heard ??= Listens.Keys.ToHashSet();

    private IReadOnlySet<long>? _heard;

    /// <summary>
    /// The rows of the edition right before a moment, as keys of <see cref="TrackKey"/> and of the offers. A day without an edition stands
    /// between two editions like any other: after it the tracks may return. With <paramref name="bySound"/> only an edition by a facet counts: the
    /// mix by the rules of v1 with the same number was another one. Only an edition of the same family counts as well: a mix of another kind of music,
    /// or one made before the families, was another one. With <paramref name="again"/> it is the edition of that moment itself, which is about to be
    /// replaced: the owner wants another one than the one on the screen.
    /// </summary>
    internal static HashSet<string> PreviousRows(SqliteConnection connection, EditionList list, int slot, DateTime at, bool bySound = false, GenreFamily? family = null,
        bool again = false) =>
        connection.Query(
        $"""
        SELECT coalesce('track:' || t.recording_id, 'track:' || m.recording_id, o.key) FROM generated_issue_item m LEFT JOIN track t ON t.id = m.track_id LEFT JOIN release_offer o ON o.id = m.offer_id
        WHERE m.issue_id = {PreviousIssue}
        """,
        r => r.GetStringOrNull(0) ?? string.Empty, PreviousOf(list, slot, at, bySound, family, again)).ToHashSet(StringComparer.Ordinal);

    /// <summary>
    /// The artists the card of the edition right before a moment named, by the same rules as <see cref="PreviousRows"/>.
    /// </summary>
    internal static HashSet<string> PreviousNames(SqliteConnection connection, int slot, DateTime at, bool bySound, GenreFamily? family, bool again) =>
        (MixSubtitle.Read(connection.Scalar<string?>($"SELECT subtitle FROM generated_issue WHERE id = {PreviousIssue}", PreviousOf(EditionCatalog.Mix, slot, at, bySound, family, again)))
            ?.Artists ?? []).ToHashSet(StringComparer.Ordinal);

    // A mix is compared with its edition of the day before and no older one. Otherwise a mix of so few tracks that they all stand in its last edition
    // would never come out again, whether the day between had no such mix or the phone was off.
    private const string PreviousIssue =
        """
        (SELECT id FROM (SELECT id, facet_model, family FROM generated_issue WHERE generator = @list AND slot = @slot AND (issue_date < @day OR @again AND issue_date = @day)
            AND issue_date >= @since
            ORDER BY issue_date DESC LIMIT 1) WHERE (@sound = 0 OR facet_model IS NOT NULL) AND family IS @family)
        """;

    private static (string, object?)[] PreviousOf(EditionList list, int slot, DateTime at, bool bySound, GenreFamily? family, bool again) =>
        [("@list", list.Generator), ("@slot", slot), ("@day", EditionSchedule.Key(list, at)),
            ("@since", list == EditionCatalog.Mix ? EditionSchedule.Format(DateOnly.FromDateTime(at).AddDays(-1)) : string.Empty), ("@sound", bySound), ("@family", GenreFamilies.Code(family)), ("@again", again)];

    /// <summary>
    /// What the mixes of the last days held, whether it was played or not: without it the best tracks return as soon as one edition has passed, and two
    /// editions take turns.
    /// </summary>
    /// <param name="connection">
    /// The library.
    /// </param>
    /// <param name="day">
    /// The day a mix is made for.
    /// </param>
    /// <param name="again">
    /// Whether the mixes of that day are made again. Then they count themselves, with what they replaced the same day and with the ones already made for
    /// the coming morning.
    /// </param>
    /// <returns>
    /// How recently and how often each recording was in any mix, from 0 to 1, and the recordings that opened one in the last <see cref="ShownDays"/> days.
    /// </returns>
    internal static (IReadOnlyDictionary<long, double> Shown, IReadOnlySet<long> Openers) ShownInMixes(SqliteConnection connection, DateOnly day, bool again = false)
    {
        var rows = connection.Query(
            """
            WITH issue AS (SELECT id, issue_date, replaced_json FROM generated_issue WHERE generator = @list AND issue_date >= @since AND (issue_date < @day OR @again))
            SELECT coalesce(t.recording_id, m.recording_id) AS recording, i.issue_date, max(m.pos = 0) FROM issue i JOIN generated_issue_item m ON m.issue_id = i.id
                LEFT JOIN track t ON t.id = m.track_id WHERE recording IS NOT NULL GROUP BY recording, i.issue_date
            UNION ALL
            SELECT coalesce(t.recording_id, CAST(r.key AS INTEGER)), i.issue_date, r.value FROM issue i, json_each(i.replaced_json) r
                LEFT JOIN network_track n ON n.num = -CAST(r.key AS INTEGER) LEFT JOIN track t ON t.id = n.owned_track_id
            """,
            r => (Recording: r.GetInt64(0), Day: EditionSchedule.ParseDay(r.GetString(1)), Opener: r.GetBoolean(2)), ("@list", RecommendationSurfaces.Mix),
            ("@since", EditionSchedule.Format(day.AddDays(-EditionStore.KeptSlotDays))), ("@day", EditionSchedule.Format(day)), ("@again", again));
        return (rows.GroupBy(r => r.Recording).ToDictionary(g => g.Key,
                g => Math.Min(1, g.Select(r => r.Day).Distinct().Sum(shown => Math.Exp(-Math.Max(0, day.DayNumber - shown.DayNumber) / ShownDays)))),
            rows.Where(r => r.Opener && day.DayNumber - r.Day.DayNumber <= ShownDays).Select(r => r.Recording).ToHashSet());
    }

    internal static string TrackKey(long recordingId) => FormattableString.Invariant($"track:{recordingId}");

    /// <summary>
    /// The recordings «Открытия недели» offered in the last four weeks and the owner left without an answer. A track that was recognised as another
    /// recording since is still the same track.
    /// </summary>
    internal static HashSet<long> OfferedLately(SqliteConnection connection, DateOnly day) => connection.Query(
        """
        SELECT DISTINCT coalesce(t.recording_id, m.recording_id) FROM generated_issue i JOIN generated_issue_item m ON m.issue_id = i.id LEFT JOIN track t ON t.id = m.track_id
        WHERE i.generator = @list AND i.issue_date > @since AND i.issue_date < @day AND coalesce(t.recording_id, m.recording_id) IS NOT NULL
            AND NOT EXISTS (SELECT 1 FROM play_event e WHERE e.recording_id IN (t.recording_id, m.recording_id) AND e.started_at_utc >= i.created_at)
            AND NOT EXISTS (SELECT 1 FROM feedback f WHERE f.target_type = 'recording' AND f.target_id IN (t.recording_id, m.recording_id) AND f.created_at_utc >= i.created_at)
            AND NOT EXISTS (SELECT 1 FROM taste_signal s WHERE s.target_type = 'recording' AND s.target_id IN (t.recording_id, m.recording_id) AND s.created_at_utc >= i.created_at)
        """,
        r => r.GetInt64(0), ("@list", RecommendationSurfaces.WeeklyDiscoveries), ("@since", EditionSchedule.Format(day.AddDays(-OfferedDays))), ("@day", EditionSchedule.Format(day)))
        .ToHashSet();

    /// <summary>
    /// The artists and the family of the last mix of each number in the days before a day while its editions are shown (<see cref="EditionStore.KeptSlotDays"/>);
    /// a mix that had no edition on the last day keeps its number. A mix made before the families has none. When the mixes of the day are made again, the
    /// numbers are the ones they have now.
    /// </summary>
    internal static Dictionary<int, (HashSet<long> Artists, GenreFamily? Family)> LastMixes(SqliteConnection connection, DateOnly day, bool again = false) => connection.Query(
        """
        SELECT slot, artists_json, family FROM generated_issue i WHERE generator = @list AND slot > 0 AND issue_date >= @since AND issue_date =
            (SELECT max(issue_date) FROM generated_issue WHERE generator = @list AND slot = i.slot AND (issue_date < @day OR @again AND issue_date = @day))
        """,
        r => (Slot: r.GetInt32(0), Artists: r.GetStringOrNull(1), Family: GenreFamilies.Parse(r.GetStringOrNull(2))), ("@list", RecommendationSurfaces.Mix),
        ("@day", EditionSchedule.Format(day)), ("@since", EditionSchedule.Format(day.AddDays(-EditionStore.KeptSlotDays))), ("@again", again))
        .ToDictionary(r => r.Slot, r => ((System.Text.Json.JsonSerializer.Deserialize(r.Artists ?? "[]", Explanations.RecommendationJson.Default.Int64Array) ?? []).ToHashSet(),
            r.Family));

    /// <summary>
    /// The middle of the facet and the family of the last mix of each number in the days before a day while its editions are shown
    /// (<see cref="EditionStore.KeptSlotDays"/>); none for a number whose last mix was made by the rules of v1 or cannot be compared with the vectors of
    /// today. A mix that had no edition on the last day keeps its number. A mix made before the families has none. When the mixes of the day are made
    /// again, the numbers are the ones they have now.
    /// </summary>
    internal static Dictionary<int, (float[] Center, GenreFamily? Family)> LastFacets(SqliteConnection connection, DateOnly day, Facets.SoundSpace space, bool again = false) => connection.Query(
        """
        SELECT slot, facet_model, facet_f16, family FROM generated_issue i WHERE generator = @list AND slot > 0 AND facet_f16 IS NOT NULL AND issue_date >= @since
            AND issue_date = (SELECT max(issue_date) FROM generated_issue WHERE generator = @list AND slot = i.slot AND (issue_date < @day OR @again AND issue_date = @day))
        """,
        r => (Slot: r.GetInt32(0), Center: space.Adopt(r.GetStringOrNull(1), Analysis.Sound.SoundMath.Unpack((byte[])r[2])), Family: GenreFamilies.Parse(r.GetStringOrNull(3))),
        ("@list", RecommendationSurfaces.Mix), ("@day", EditionSchedule.Format(day)), ("@since", EditionSchedule.Format(day.AddDays(-EditionStore.KeptSlotDays))), ("@again", again))
        .Where(r => r.Center is not null).ToDictionary(r => r.Slot, r => (r.Center!, r.Family));

    // Heard is heard, also in a session that is not counted: what the owner knows is no discovery. How often it sounded is learned only
    // from what the recommendations may know.
    private static Dictionary<long, ListenCount> ReadListens(SqliteConnection connection, long now)
    {
        var result = new Dictionary<long, ListenCount>();
        foreach (var listen in connection.Query(
            $"""
            SELECT e.recording_id, e.started_at_utc, {TasteEvents.EligibleListen} FROM play_event e
            WHERE e.started_at_utc <= @now AND {TasteEvents.HeardListen}
            """,
            r => (Recording: r.GetInt64(0), At: r.GetInt64(1), Counts: r.GetBoolean(2)), ("@now", now)))
        {
            ref var sum = ref System.Runtime.InteropServices.CollectionsMarshal.GetValueRefOrAddDefault(result, listen.Recording, out _);
            var age = (now - listen.At) / DayMs;
            var last = Math.Max(sum.LastUtc, listen.At);
            sum = !listen.Counts ? sum with { LastUtc = last } : new ListenCount(sum.Count + 1, last, sum.Month + (age <= 30 ? 1 : 0),
                sum.MonthWeight + (age <= 30 ? Math.Pow(2, -age / MonthHalfLifeDays) : 0), sum.Old + (age >= 90 ? 1 : 0));
        }

        return result;
    }

    // A session that is not counted and a playlist that is left out say nothing about the mood or the hour.
    private static Dictionary<long, double> ReadWeek(SqliteConnection connection, long now) => connection.Query(
        $"""
        SELECT e.recording_id, sum(e.played_ms) FROM play_event e
        WHERE e.started_at_utc BETWEEN @since AND @now AND e.played_ms >= 30000 AND {TasteEvents.EligibleListen} GROUP BY e.recording_id
        """,
        r => (r.GetInt64(0), r.GetDouble(1)), ("@since", now - (long)(MoodDays * DayMs)), ("@now", now)).ToDictionary(l => l.Item1, l => l.Item2);

    private static List<TimedListen> ReadTimed(SqliteConnection connection, long now) => connection.Query(
        $"""
        SELECT e.recording_id, e.started_at_utc, e.tz_offset_min, e.played_ms FROM play_event e
        WHERE e.started_at_utc BETWEEN @since AND @now AND e.counted = 1 AND e.surface_type <> 'import' AND {TasteEvents.CountedListen} ORDER BY e.started_at_utc, e.id
        """,
        r => new TimedListen(r.GetInt64(0), DateTimeOffset.FromUnixTimeMilliseconds(r.GetInt64(1)).AddMinutes(r.GetInt64(2)).DateTime, r.GetInt64(3)),
        ("@since", now - (long)(SlotDays * DayMs)), ("@now", now));

    private static List<NewRelease> ReadNewReleases(SqliteConnection connection, DateOnly today)
    {
        var followed = connection.Query(
            """
            SELECT f.release_key, a.name, a.mbid, a.id, f.title, f.first_release_date FROM follow_release f JOIN artist a ON a.id = f.artist_id
            WHERE f.is_new = 1 AND a.followed = 1 ORDER BY f.first_release_date DESC, f.release_key
            """,
            r => new NewRelease(r.GetString(0), r.GetString(1), r.GetStringOrNull(2), r.GetInt64(3), r.GetString(4), r.GetStringOrNull(5), true));
        var feed = connection.Query(
            """
            SELECT f.release_group, coalesce(a.name, f.artist), f.artist_mbid, a.id, f.title, f.release_date FROM fresh_release f LEFT JOIN artist a ON a.mbid = f.artist_mbid
            ORDER BY f.release_date DESC, f.release_group, a.id
            """,
            r => new NewRelease(r.GetString(0), r.GetString(1), r.GetString(2), r.GetInt64OrNull(3), r.GetString(4), r.GetString(5), false));
        return followed.Concat(feed).Where(r => FollowDates.IsFresh(r.Date, today)).DistinctBy(r => r.Group).ToList();
    }
}
