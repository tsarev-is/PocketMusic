using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;
using PocketMusic.Core.Analysis.Sound;
using PocketMusic.Core.Background;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Metadata;
using PocketMusic.Core.Metadata.Enrichment;
using PocketMusic.Core.Metadata.Outbound;
using PocketMusic.Core.Platform;
using PocketMusic.Core.Recommendations.Editions;
using PocketMusic.Core.Recommendations.Explanations;
using PocketMusic.Core.Recommendations.Fragments;
using PocketMusic.Core.Recommendations.Graph;
using PocketMusic.Core.Recommendations.Ranking;
using PocketMusic.Core.Recommendations.Taste;
using PocketMusic.Core.Search.Matching;
using PocketMusic.Core.Search.Online;
using PocketMusic.Core.Search.Text;
using PocketMusic.Core.Sources;

namespace PocketMusic.Core.NetworkTracks;

/// <summary>
/// Fills the pool of network tracks on Wi-Fi, at night or whenever the app is not on the screen, in the operation «Кандидаты "Открытий"»: the
/// tracks of artists that are connected in the graph with the artists of the collection but are not in it. Only the names of these artists go out, in the order of the age of their last
/// answer, so that the order of the searches does not tell whom the owner likes most.
/// </summary>
public sealed class NetworkPoolJob
{
    /// <summary>
    /// How many searches one night may make, beside those of the shelf «Можно скачать».
    /// </summary>
    public const int Budget = 100;

    /// <summary>
    /// How many candidates the pool holds.
    /// </summary>
    public const int PoolSize = 600;

    /// <summary>
    /// How many tracks of one artist the pool takes from an answer.
    /// </summary>
    public const int PerArtist = 5;

    /// <summary>
    /// How long a candidate stays without being offered.
    /// </summary>
    public static readonly TimeSpan Life = TimeSpan.FromDays(28);

    // More artists than the pool can hold: the ones a source does not know leave their place to others.
    private const int Artists = 250;
    private const int ArtistStyles = 3;
    private const int NightEnd = 6;
    private const double SameArtist = 0.9;

    // An artist is asked about again before its candidates leave the pool.
    private static readonly TimeSpan Fresh = TimeSpan.FromDays(14);

    // The system stops a job after ten minutes.
    private static readonly TimeSpan Portion = TimeSpan.FromMinutes(8);

    private readonly LibraryDbWriter _writer;
    private readonly AffinityStore _affinities;
    private readonly ArtistGraphStore _graph;
    private readonly ExternalServices _services;
    private readonly ICandidateSource? _source;
    private readonly INetworkStatus _network;
    private readonly TimeProvider _clock;
    private readonly ILogger<NetworkPoolJob> _logger;
    private readonly IPlayingTracks? _playing;
    private readonly ICandidateSound? _sound;
    private readonly AppPresence? _presence;

    /// <summary>
    /// Creates the job.
    /// </summary>
    /// <param name="writer">
    /// The library.
    /// </param>
    /// <param name="affinities">
    /// The taste: whose neighbours are looked for.
    /// </param>
    /// <param name="graph">
    /// The graph of artists.
    /// </param>
    /// <param name="services">
    /// The switches of «Внешние сервисы».
    /// </param>
    /// <param name="sources">
    /// The searches of the night; only YouTube Music has streams for the radio.
    /// </param>
    /// <param name="network">
    /// The network.
    /// </param>
    /// <param name="clock">
    /// The clock with the time zone of the phone.
    /// </param>
    /// <param name="logger">
    /// The log.
    /// </param>
    /// <param name="playing">
    /// Whether music plays: then the job waits.
    /// </param>
    /// <param name="sound">
    /// Hears fragments, when a sound model is on the phone.
    /// </param>
    /// <param name="presence">
    /// Whether the app is on the screen: then the job waits. Without it the job keeps to the night.
    /// </param>
    public NetworkPoolJob(LibraryDbWriter writer, AffinityStore affinities, ArtistGraphStore graph, ExternalServices services, IEnumerable<ICandidateSource> sources,
        INetworkStatus network, TimeProvider clock, ILogger<NetworkPoolJob> logger, IPlayingTracks? playing = null, ICandidateSound? sound = null,
        AppPresence? presence = null)
    {
        (_writer, _affinities, _graph, _services, _network, _clock, _logger, _playing, _sound) = (writer, affinities, graph, services, network, clock, logger, playing, sound);
        _presence = presence;
        _source = sources.FirstOrDefault(s => NetworkTrackIds.IsSupported(s.Id));
    }

    private long Now => _clock.GetUtcNow().ToUnixTimeMilliseconds();

    private DateTimeOffset Local => _clock.GetLocalNow();

    // A night begins in the evening: what is asked after midnight belongs to the day before.
    private string Night => NetworkTrackStore.Day(Local.AddHours(-12));

    /// <summary>
    /// Fills the pool as far as the budget of the night goes, then hears fragments with what the shelf left of its own.
    /// </summary>
    /// <param name="cancellationToken">
    /// Stops the work; what was found stays.
    /// </param>
    /// <returns>
    /// <see cref="GraphRefreshOutcome.Deferred"/> when the conditions have ended before the work.
    /// </returns>
    public async Task<GraphRefreshOutcome> RunAsync(CancellationToken cancellationToken)
    {
        await ExpireAsync(cancellationToken).ConfigureAwait(false);
        if (!_services.IsOperationEnabled(OutboundOperation.DiscoveryCandidates) || _source is not { IsEnabled: true } source)
        {
            return GraphRefreshOutcome.Disabled;
        }

        if (!MayAsk())
        {
            return GraphRefreshOutcome.Deferred;
        }

        try
        {
            var found = await SearchAsync(source, cancellationToken).ConfigureAwait(false);
            var heard = await HearAsync(cancellationToken).ConfigureAwait(false);
            _logger.LogInformation("The pool of network tracks got {Found} tracks, {Heard} fragments were heard.", found, heard);
            return GraphRefreshOutcome.Done;
        }
        catch (Exception exception) when (exception is OutboundWifiRequiredException or PlaybackDeferredException)
        {
            return GraphRefreshOutcome.Deferred;
        }
        catch (OutboundServiceDisabledException)
        {
            return GraphRefreshOutcome.Disabled;
        }
    }

    /// <summary>
    /// Takes out what nobody was offered for four weeks. It needs no network and no permission, so it runs also while the search is switched off.
    /// </summary>
    /// <param name="cancellationToken">
    /// Cancels before the writing.
    /// </param>
    /// <returns>
    /// A task that completes with the pool cleared.
    /// </returns>
    public async Task ExpireAsync(CancellationToken cancellationToken = default)
    {
        await _writer.Ready.WaitAsync(cancellationToken).ConfigureAwait(false);
        await _writer.ExecuteAsync(c =>
        {
            NetworkTrackTable.LinkArtists(c);
            NetworkTrackTable.Expire(c, Now - (long)Life.TotalMilliseconds);
            c.Execute("DELETE FROM network_pool_night WHERE night < @night", ("@night", Night));
        }, cancellationToken).ConfigureAwait(false);
    }

    private bool IsNight => Local.Hour is >= EditionSchedule.NightHour and < NightEnd;

    private bool MayAsk() => (OwnerRun.IsAsked || (_presence is { } presence ? !presence.IsVisible : IsNight)) && _network is { IsConnected: true, IsUnmetered: true } && _playing is not { IsPlaying: true };

    private void Check(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        PlaybackDeferredException.ThrowIfHeld(() => _playing is not { IsPlaying: true });
        if (!MayAsk())
        {
            throw new OutboundWifiRequiredException();
        }

        if (!_services.IsOperationEnabled(OutboundOperation.DiscoveryCandidates))
        {
            throw new OutboundServiceDisabledException();
        }
    }

    private async Task<int> SearchAsync(ICandidateSource source, CancellationToken token)
    {
        var profile = await _affinities.LoadAsync(token).ConfigureAwait(false);
        var graph = await _graph.LoadAsync(token).ConfigureAwait(false);
        var now = _clock.GetUtcNow();
        var offset = _clock.LocalTimeZone.GetUtcOffset(now);
        var wanted = await _writer.Database.ReadAsync(c => Wanted(c, profile, graph, now, offset), token).ConfigureAwait(false);
        Exception? stopped = null;

        // One intent for an artist: «Что приложение отправляло» shows whose name went out. The budget is that of the night and is written before
        // each request.
        OutboundIntent IntentOf(string artist) => OutboundIntent.DiscoveryCandidates(() => _playing is not { IsPlaying: true }, async (_, requestToken) =>
        {
            try
            {
                Check(requestToken);
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                stopped = exception;
                throw;
            }

            if (!await _writer.ExecuteAsync(c => c.Execute(
                """
                INSERT INTO network_pool_night (night, searches) VALUES (@night, 1)
                ON CONFLICT (night) DO UPDATE SET searches = searches + 1 WHERE searches < @most
                """, ("@night", Night), ("@most", Budget)) > 0, requestToken).ConfigureAwait(false))
            {
                throw new RequestBudgetException();
            }
        }, artist);
        var added = 0;
        foreach (var artist in wanted)
        {
            Check(token);
            var (spent, held) = await _writer.Database.ReadAsync(c => (c.Scalar<int>("SELECT searches FROM network_pool_night WHERE night = @night", ("@night", Night)),
                c.Scalar<int>("SELECT count(*) FROM network_track WHERE pooled = 1")), token).ConfigureAwait(false);
            if (spent >= Budget || held >= PoolSize)
            {
                break;
            }

            try
            {
                var answer = await source.FindTracksAsync(artist.Name, IntentOf(artist.Name), token).ConfigureAwait(false);
                added += await StoreAsync(artist, Choose(artist, answer), PoolSize - held, token).ConfigureAwait(false);
            }
            catch (RequestBudgetException)
            {
                break;
            }
            catch (SourceSearchException exception)
            {
                // A source reports everything as its own failure, also that the night has ended.
                if (stopped is { } reason)
                {
                    System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(reason);
                }

                _logger.LogInformation("{Source} did not answer about an artist ({Failure}).", source.Id, exception.Failure);
                if (exception.Failure == SourceFailure.Blocked)
                {
                    break;
                }
            }
        }

        return added;
    }

    private sealed record Artist(string Name, string? Mbid, IReadOnlyList<string> Styles);

    // The artists closest to the taste are chosen here; the order in which they are asked about is the age of the last answer.
    private static List<Artist> Wanted(SqliteConnection connection, TasteProfile profile, ArtistGraph graph, DateTimeOffset now, TimeSpan offset)
    {
        var data = RankingData.Read(connection, now.ToUnixTimeMilliseconds(), offset);
        var seeds = Ranker.Seeds(data.Context(profile, graph, 1, 0));
        if (seeds.Count == 0)
        {
            // No taste yet: the artists the collection has most of.
            foreach (var group in data.Pool.Where(t => t.ArtistIds.Count > 0).GroupBy(t => data.Nodes[t.ArtistIds[0]]))
            {
                seeds[group.Key] = group.Count();
            }
        }

        // Every artist of the library, also a hidden one: a name of the collection never goes out.
        var own = connection.Query("SELECT name, mbid FROM artist", r => (Name: TextNormalizer.Normalize(r.GetString(0)), Mbid: r.GetStringOrNull(1)));
        var names = own.Select(a => a.Name).ToHashSet(StringComparer.Ordinal);
        var nodes = own.Where(a => a.Mbid is not null).Select(a => ArtistGraph.Node(a.Mbid!)).ToHashSet(StringComparer.Ordinal);
        var before = now.ToUnixTimeMilliseconds() - (long)Fresh.TotalMilliseconds;

        // «Никогда» and the last answer belong to the artist, not to a namesake with another identifier.
        var known = connection.Query("SELECT a.name, a.mbid, a.never_at IS NOT NULL, coalesce(s.asked_at, 0) FROM network_artist a LEFT JOIN network_search s ON s.artist_num = a.num",
            r => (Key: TextNormalizer.Normalize(r.GetString(0)), Node: r.GetStringOrNull(1) is { } mbid ? ArtistGraph.Node(mbid) : null, Never: r.GetBoolean(2), Asked: r.GetInt64(3)))
            .ToLookup(a => a.Key, StringComparer.Ordinal);
        (bool Never, long Asked) Known(string? node, string key)
        {
            var same = known[key].Where(a => a.Node is null || node is null || a.Node == node).ToList();
            return (same.Any(a => a.Never), same.Select(a => a.Asked).DefaultIfEmpty().Max());
        }

        var styles = data.Pool.Where(t => t.ArtistIds.Count > 0).GroupBy(t => data.Nodes[t.ArtistIds[0]]).ToDictionary(g => g.Key,
            g => g.SelectMany(t => t.Styles).GroupBy(s => s, StringComparer.Ordinal).ToDictionary(s => s.Key, s => (double)s.Count() / g.Count(), StringComparer.Ordinal), StringComparer.Ordinal);
        var neighbours = graph.Rank(seeds).Where(r => r.Key.StartsWith("mbid:", StringComparison.Ordinal) && !nodes.Contains(r.Key) && data.Names.ContainsKey(r.Key))
            .OrderByDescending(r => r.Value).ThenBy(r => r.Key, StringComparer.Ordinal).Select(r => (Node: (string?)r.Key, Name: data.Names[r.Key]));
        var shelf = connection.Query("SELECT offer_json FROM discovery_candidate ORDER BY prior DESC, key", r => r.GetString(0)).Select(ReadOffer).OfType<ReleaseOffer>()
            .Select(o => (Node: o.ArtistMbid is { } mbid ? ArtistGraph.Node(mbid) : null, Name: o.Artist)).Where(a => a.Node is null || !nodes.Contains(a.Node));
        return neighbours.Concat(shelf).Select(a => (a.Node, a.Name, Key: TextNormalizer.Normalize(a.Name))).Where(a => a.Key.Length > 0 && !names.Contains(a.Key))
            .Select(a => (a.Node, a.Name, a.Key, Known: Known(a.Node, a.Key))).Where(a => !a.Known.Never)
            .DistinctBy(a => a.Key).Take(Artists).Where(a => a.Known.Asked < before)
            .OrderBy(a => a.Known.Asked).ThenBy(a => a.Key, StringComparer.Ordinal)
            .Select(a => new Artist(a.Name, a.Node?["mbid:".Length..], a.Node is null ? [] : StylesOf(graph, a.Node, styles))).ToList();
    }

    private static ReleaseOffer? ReadOffer(string json)
    {
        try
        {
            return System.Text.Json.JsonSerializer.Deserialize(json, RecommendationJson.Default.ReleaseOffer);
        }
        catch (System.Text.Json.JsonException)
        {
            return null;
        }
    }

    // The search tells no styles: an artist is taken to play what its neighbours in the collection play.
    private static IReadOnlyList<string> StylesOf(ArtistGraph graph, string node, Dictionary<string, Dictionary<string, double>> styles)
    {
        var sums = new Dictionary<string, double>(StringComparer.Ordinal);
        foreach (var neighbour in graph.Neighbours(node))
        {
            foreach (var (style, share) in styles.GetValueOrDefault(neighbour.Node) ?? [])
            {
                sums[style] = sums.GetValueOrDefault(style) + neighbour.Strength * share;
            }
        }

        return sums.OrderByDescending(s => s.Value).ThenBy(s => s.Key, StringComparer.Ordinal).Take(ArtistStyles).Select(s => s.Key).ToArray();
    }

    // Recordings of the artist itself, as they were released: no live takes, remixes, covers and changed tempos, whatever the filters say now.
    private static IReadOnlyList<PoolTrack> Choose(Artist artist, IReadOnlyList<RawResult> answer) => answer
        .Where(r => r is { Kind: RawKind.Track, ArtistIsChannel: false, Restriction: SourceRestriction.None } && r.StreamAvailable != false && NetworkTrackIds.IsSupported(r.Source) &&
            RecordingMatcher.ArtistSimilarity([artist.Name], r.Artists) >= SameArtist)
        .Select(r => (Raw: r, Copy: ResultNormalizer.Normalize(r)))
        .Where(r => r.Copy.Title.Length > 0 && (r.Copy.Version & Unwanted) == 0)
        .DistinctBy(r => TextNormalizer.Normalize(r.Copy.Title), StringComparer.Ordinal).Take(PerArtist)
        .Select(r => new PoolTrack(r.Raw, r.Copy.Title, artist.Name, NetworkTrackIds.VersionCode(r.Copy.Version), artist.Styles)).ToArray();

    private const RecordingVersion Unwanted = RecordingVersion.Live | RecordingVersion.Remix | RecordingVersion.Cover | RecordingVersion.Karaoke | RecordingVersion.Altered |
        RecordingVersion.Tribute | RecordingVersion.Lullaby | RecordingVersion.Instrumental | RecordingVersion.Piano;

    private Task<int> StoreAsync(Artist artist, IReadOnlyList<PoolTrack> tracks, int room, CancellationToken token) => _writer.ExecuteAsync(c =>
    {
        var now = Now;
        var num = NetworkTrackTable.ArtistNum(c, artist.Name, artist.Mbid);
        c.Execute("INSERT INTO network_search VALUES (@num, @now) ON CONFLICT (artist_num) DO UPDATE SET asked_at = excluded.asked_at", ("@num", num), ("@now", now));
        var added = 0;
        foreach (var track in tracks)
        {
            if (added < room && NetworkTrackTable.Add(c, track, num, now))
            {
                added++;
            }
        }

        return added;
    }, token);

    // The fragments belong to the budget of the shelf: they are taken only once its week is made.
    private async Task<int> HearAsync(CancellationToken token)
    {
        // The model loads the processor for minutes: that stays at night.
        if (!IsNight || _sound is not { IsReady: true } sound || sound.IsHot)
        {
            return 0;
        }

        var week = EditionSchedule.Format(EditionSchedule.ShelfWeek(Local.DateTime));
        var waiting = await _writer.Database.ReadAsync(c => c.Scalar<long>(
            "SELECT EXISTS (SELECT 1 FROM discovery_shelf WHERE week = @week AND done_at IS NOT NULL AND fragments < @most)", ("@week", week), ("@most", DiscoveryShelf.Fragments)) == 0 ? []
            : c.Query(
                """
                SELECT -num FROM (SELECT num, sound_model, row_number() OVER (PARTITION BY artist_num ORDER BY num) place FROM network_track WHERE pooled = 1)
                WHERE sound_model IS NOT @model ORDER BY place, num LIMIT @most
                """, r => r.GetInt64(0), ("@model", sound.Model), ("@most", DiscoveryShelf.Fragments)), token).ConfigureAwait(false);
        if (waiting.Count == 0)
        {
            return 0;
        }

        var heard = 0;
        var started = _clock.GetTimestamp();
        var intent = OutboundIntent.DiscoveryCandidates(MayAsk, (_, requestToken) =>
        {
            Check(requestToken);
            return Task.CompletedTask;
        });
        sound.Clear();
        var ear = sound.Begin();
        try
        {
            foreach (var track in await _writer.Database.ReadAsync(c => NetworkTrackTable.Read(c, waiting), token).ConfigureAwait(false))
            {
                Check(token);
                if (sound.IsHot || _clock.GetElapsedTime(started) >= Portion || track.Copy is not { } copy)
                {
                    break;
                }

                var (outcome, vector) = await ear.HearAsync(copy, intent, ReserveAsync, token).ConfigureAwait(false);
                if (outcome is HearOutcome.Refused or HearOutcome.NoModel)
                {
                    break;
                }

                if (outcome != HearOutcome.Heard)
                {
                    Check(token);
                }

                // A track without a fragment is not asked for again by this model.
                await _writer.ExecuteAsync(c => c.Execute("UPDATE network_track SET sound_model = @model, sound_vec = @vector WHERE num = -@id",
                    ("@model", sound.Model), ("@vector", vector is null ? null : SoundMath.Pack(vector)), ("@id", track.TrackId)), token).ConfigureAwait(false);
                heard += vector is null ? 0 : 1;
            }
        }
        finally
        {
            ear.Dispose();
            sound.Clear();
        }

        return heard;

        Task<bool> ReserveAsync(CancellationToken requestToken)
        {
            Check(requestToken);
            return _writer.ExecuteAsync(c => c.Execute("UPDATE discovery_shelf SET fragments = fragments + 1 WHERE week = @week AND fragments < @most",
                ("@week", week), ("@most", DiscoveryShelf.Fragments)) > 0, requestToken);
        }
    }
}
