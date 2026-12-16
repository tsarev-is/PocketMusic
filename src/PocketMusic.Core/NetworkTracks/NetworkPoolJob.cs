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
using PocketMusic.Core.Recommendations.Facets;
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
/// tracks of artists that are connected in the graph with the artists of the collection but are not in it. The search is shared between the mixes,
/// so that the largest part of the taste does not take it all. Only the names of these artists go out, in the order of the age of their last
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
    /// How long a candidate stays without being offered. A full pool lets one go earlier when the search no longer looks for its artist.
    /// </summary>
    public static readonly TimeSpan Life = TimeSpan.FromDays(28);

    // More artists than the pool can hold: the ones a source does not know leave their place to others.
    private const int Artists = 250;
    private const int ArtistStyles = 3;
    private const int NightEnd = 6;
    private const double SameArtist = 0.9;

    // The part of the search the whole taste keeps for the radio, also beside many mixes.
    private const double WholeShare = 0.2;

    // The part of the rest the mixes share equally; the other part goes by the number of liked artists of each mix.
    private const double EqualShare = 0.5;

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
    private readonly BackgroundPower? _power;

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
    /// <param name="power">
    /// The charger and the battery: without power the job waits.
    /// </param>
    public NetworkPoolJob(LibraryDbWriter writer, AffinityStore affinities, ArtistGraphStore graph, ExternalServices services, IEnumerable<ICandidateSource> sources,
        INetworkStatus network, TimeProvider clock, ILogger<NetworkPoolJob> logger, IPlayingTracks? playing = null, ICandidateSound? sound = null,
        AppPresence? presence = null, BackgroundPower? power = null)
    {
        (_writer, _affinities, _graph, _services, _network, _clock, _logger, _playing, _sound) = (writer, affinities, graph, services, network, clock, logger, playing, sound);
        (_presence, _power) = (presence, power);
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
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            // The calm ended while the candidates were calculated.
            return GraphRefreshOutcome.Deferred;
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

    private bool MayAsk() => (OwnerRun.IsAsked || (_presence is { } presence ? !presence.IsVisible : IsNight) && _power?.Allows != false) &&
        _network is { IsConnected: true, IsUnmetered: true } && _playing is not { IsPlaying: true };

    private void Check(CancellationToken token)
    {
        ScheduledRun.Check(token);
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

        // The calculation walks the graph once for every part: it stops as soon as the app comes to the screen, music plays or the Wi-Fi is gone.
        Plan plan;
        using (var calm = _presence is { } presence && _playing is { } playing ? new BackgroundCalm(presence, playing, _network, _power).Begin(token) : null)
        {
            var watch = calm?.Token ?? token;
            plan = await _writer.Database.ReadAsync(c => Wanted(c, profile, graph, now, offset, watch), watch).ConfigureAwait(false);

            // A plan the calm ended in the middle of may be cut short: it is made again next time.
            watch.ThrowIfCancellationRequested();
        }

        // The part of every artist the pool knows; one that is asked about now joins it when its tracks are stored.
        var artists = await _writer.Database.ReadAsync(c => c.Query("SELECT num, name, mbid FROM network_artist",
            r => (Num: r.GetInt64(0), Part: plan.PartOf(r.GetString(1), r.GetStringOrNull(2)))).Where(a => a.Part >= 0).ToDictionary(a => a.Num, a => a.Part), token)
            .ConfigureAwait(false);
        Exception? stopped = null;

        // One intent for an artist: «Что приложение отправляло» shows whose name went out. The budget is that of the night and is written before
        // each request, with the part it goes to: a request cut short still counts for its part when the night goes on.
        OutboundIntent IntentOf(Artist artist) => OutboundIntent.DiscoveryCandidates(() => _playing is not { IsPlaying: true }, async (_, requestToken) =>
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
                INSERT INTO network_pool_night (night, searches, parts) VALUES (@night, 1, json_object(@part, 1))
                ON CONFLICT (night) DO UPDATE SET searches = searches + 1,
                    parts = json_set(coalesce(parts, '{}'), '$."' || @part || '"', coalesce(json_extract(parts, '$."' || @part || '"'), 0) + 1)
                WHERE searches < @most
                """, ("@night", Night), ("@part", plan.Keys[artist.Part]), ("@most", Budget)) > 0, requestToken).ConfigureAwait(false))
            {
                throw new RequestBudgetException();
            }
        }, artist.Name);
        var added = 0;
        foreach (var artist in plan.Ask)
        {
            Check(token);
            var (spent, room) = await _writer.Database.ReadAsync(c => (c.Scalar<int>("SELECT searches FROM network_pool_night WHERE night = @night", ("@night", Night)),
                Room(c, plan, artists, artist.Part)), token).ConfigureAwait(false);
            if (spent >= Budget)
            {
                break;
            }

            // The part of the artist holds its share of a full pool: the request is left for the other parts.
            if (room.Free + room.Yielding.Count <= 0)
            {
                continue;
            }

            try
            {
                var answer = await source.FindTracksAsync(artist.Name, IntentOf(artist), token).ConfigureAwait(false);
                added += await StoreAsync(artist, Choose(artist, answer), plan, artists, token).ConfigureAwait(false);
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

    private sealed record Artist(string Name, string? Mbid, IReadOnlyList<string> Styles, int Part);

    private sealed record Candidate(string? Node, string Name, string Key, long Asked);

    // A part of the taste the search is shared between: a mix, which looks only for artists whose tracks would come into it, the ones of its family, or
    // the whole taste, which the radio ranks by. The key names it among the requests of a night: a mix by its number.
    private sealed record Part(Dictionary<string, double> Seeds, double Share, int? Mix, string Key);

    private const string RadioPart = "radio";

    // What the search looks for: the artists to ask about in their order, the share of every part and the part of every chosen artist, also of one whose
    // answer is fresh.
    private sealed class Plan(List<Artist> ask, double[] shares, string[] keys, IReadOnlyCollection<(string? Node, string Key, int Part)> chosen)
    {
        private readonly Dictionary<string, int> _nodes = chosen.Where(c => c.Node is not null).DistinctBy(c => c.Node)
            .ToDictionary(c => c.Node!, c => c.Part, StringComparer.Ordinal);

        private readonly ILookup<string, (string? Node, int Part)> _keys = chosen.ToLookup(c => c.Key, c => (c.Node, c.Part), StringComparer.Ordinal);

        internal List<Artist> Ask => ask;

        internal double[] Shares => shares;

        internal string[] Keys => keys;

        // The part of an artist of the pool, or -1 when the search no longer looks for it: by the MBID when the artist has one, otherwise by the name,
        // which a namesake with another MBID does not share. An artist the graph knows by a newer name is still the same.
        internal int PartOf(string name, string? mbid)
        {
            var node = mbid is null ? null : ArtistGraph.Node(mbid);
            if (node is not null && _nodes.TryGetValue(node, out var part))
            {
                return part;
            }

            return _keys[TextNormalizer.Normalize(name)].Where(c => c.Node is null || node is null).Select(c => c.Part).DefaultIfEmpty(-1).First();
        }
    }

    // The artists closest to each part of the taste are chosen here, each part as far as its share goes. The order in which they are asked about keeps the
    // shares too; within a part it is the age of the last answer, then the name.
    private static Plan Wanted(SqliteConnection connection, TasteProfile profile, ArtistGraph graph, DateTimeOffset now, TimeSpan offset, CancellationToken token)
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

        // «Никогда» and the last answer belong to the artist, not to a namesake with another identifier, also when the pool knows it by an older name.
        var artists = connection.Query("SELECT a.name, a.mbid, a.never_at IS NOT NULL, coalesce(s.asked_at, 0) FROM network_artist a LEFT JOIN network_search s ON s.artist_num = a.num",
            r => (Key: TextNormalizer.Normalize(r.GetString(0)), Node: r.GetStringOrNull(1) is { } mbid ? ArtistGraph.Node(mbid) : null, Never: r.GetBoolean(2), Asked: r.GetInt64(3)));
        var known = artists.ToLookup(a => a.Key, StringComparer.Ordinal);
        var renamed = artists.Where(a => a.Node is not null).ToLookup(a => a.Node!, StringComparer.Ordinal);
        (bool Never, long Asked) Known(string? node, string key)
        {
            var same = known[key].Where(a => a.Node is null || node is null || a.Node == node).Concat(node is null ? [] : renamed[node]).ToList();
            return (same.Any(a => a.Never), same.Select(a => a.Asked).DefaultIfEmpty().Max());
        }

        // The ones the owner may hear: not of the collection and without «Никогда».
        IEnumerable<Candidate> Open(IEnumerable<(string? Node, string Name)> artists) => artists.Select(a => (a.Node, a.Name, Key: TextNormalizer.Normalize(a.Name)))
            .Where(a => a.Key.Length > 0 && !names.Contains(a.Key)).Select(a => (a.Node, a.Name, a.Key, Known: Known(a.Node, a.Key))).Where(a => !a.Known.Never)
            .Select(a => new Candidate(a.Node, a.Name, a.Key, a.Known.Asked));

        var styles = data.Pool.Where(t => t.ArtistIds.Count > 0).GroupBy(t => data.Nodes[t.ArtistIds[0]]).ToDictionary(g => g.Key,
            g => g.SelectMany(t => t.Styles).GroupBy(s => s, StringComparer.Ordinal).ToDictionary(s => s.Key, s => (double)s.Count() / g.Count(), StringComparer.Ordinal), StringComparer.Ordinal);
        var families = GenreFamilies.Read(connection, data.Pool, data.Sounds).Families;
        var kinds = GenreFamilies.OfArtists(data.Pool, families, data.Nodes);
        var local = now.ToOffset(offset);
        var (parts, mixes) = Parts(connection, data, seeds, families, kinds, DateOnly.FromDateTime(local.DateTime));
        var whole = parts.FindIndex(p => p.Mix is null);
        var fits = new Dictionary<string, IReadOnlyList<int>>(StringComparer.Ordinal);
        IReadOnlyList<int> Fit(string node) => fits.TryGetValue(node, out var known) ? known : fits[node] = Destinations(graph, node, mixes, kinds, StylesOf(graph, node, styles));
        IEnumerable<Candidate> Ranked(Part part)
        {
            token.ThrowIfCancellationRequested();
            var ranked = Open(graph.Rank(part.Seeds, token).Where(r => r.Key.StartsWith("mbid:", StringComparison.Ordinal) && !nodes.Contains(r.Key) && data.Names.ContainsKey(r.Key))
                .OrderByDescending(r => r.Value).ThenBy(r => r.Key, StringComparer.Ordinal).Select(r => ((string?)r.Key, data.Names[r.Key])));

            // A mix takes only the artists whose tracks would come into it; what its walk reaches through other mixes is left to the whole taste.
            return part.Mix is { } mix ? ranked.Where(c =>
            {
                token.ThrowIfCancellationRequested();
                return Fit(c.Node!).Contains(mix);
            }) : ranked;
        }

        var neighbours = Share(parts.Select(p => (Ranked(p), p.Share)).ToList(), a => a.Key, Artists);
        var shelf = Open(connection.Query("SELECT offer_json FROM discovery_candidate ORDER BY prior DESC, key", r => r.GetString(0)).Select(ReadOffer).OfType<ReleaseOffer>()
            .Select(o => (Node: o.ArtistMbid is { } mbid ? ArtistGraph.Node(mbid) : null, Name: o.Artist)).Where(a => a.Node is null || !nodes.Contains(a.Node)));
        var chosen = neighbours.Concat(shelf.Select(a => (Item: a, Part: whole))).DistinctBy(a => a.Item.Key).Take(Artists).ToList();
        var stale = parts.Select((p, i) => ((IEnumerable<Candidate>)chosen.Where(a => a.Part == i && a.Item.Asked < before).Select(a => a.Item)
            .OrderBy(a => a.Asked).ThenBy(a => a.Key, StringComparer.Ordinal), p.Share)).ToList();

        // A night of runs the app or music cut short goes on where it stopped: the requests already made tonight count for their parts.
        var tonight = connection.Query("SELECT p.key, p.value FROM network_pool_night n, json_each(n.parts) p WHERE n.night = @night",
            r => (Key: r.GetString(0), Count: r.GetInt32(1)), ("@night", NetworkTrackStore.Day(local.AddHours(-12)))).ToDictionary(p => p.Key, p => p.Count, StringComparer.Ordinal);
        var ask = Share(stale, a => a.Key, int.MaxValue, [.. parts.Select(p => tonight.GetValueOrDefault(p.Key))])
            .Select(a => new Artist(a.Item.Name, a.Item.Node?["mbid:".Length..], a.Item.Node is null ? [] : StylesOf(graph, a.Item.Node, styles), a.Part)).ToList();
        return new Plan(ask, [.. parts.Select(p => p.Share)], [.. parts.Select(p => p.Key)], chosen.Select(a => (a.Item.Node, a.Item.Key, a.Part)).ToList());
    }

    /// <summary>
    /// The parts of the taste the search is shared between: every mix shown now, which starts from the liked artists of its last edition, and the whole
    /// taste as the radio ranks it, which keeps <see cref="WholeShare"/> of the search. Of the rest, half is shared equally between the mixes, the other half
    /// goes by the number of liked artists of every mix, so that a small mix gets enough for its share of the new and a large one more. Without mixes the
    /// whole taste is the only part.
    /// </summary>
    /// <param name="connection">
    /// The library.
    /// </param>
    /// <param name="data">
    /// The collection.
    /// </param>
    /// <param name="taste">
    /// The seeds of the whole taste by the node of each artist.
    /// </param>
    /// <param name="families">
    /// The family of every recording of the collection.
    /// </param>
    /// <param name="kinds">
    /// The families of the recordings of every artist of the collection, by its node.
    /// </param>
    /// <param name="today">
    /// The local day.
    /// </param>
    /// <returns>
    /// The parts with shares that add up to one, the whole taste last; how much of every artist of the mixes belongs to each mix, by its node, and the
    /// family of every mix.
    /// </returns>
    private static (List<Part> Parts, Mixes Mixes) Parts(SqliteConnection connection, RankingData data, IReadOnlyDictionary<string, double> taste,
        IReadOnlyDictionary<long, GenreFamily> families, IReadOnlyDictionary<string, Dictionary<GenreFamily, double>> kinds, DateOnly today)
    {
        var all = new Dictionary<string, double>(taste, StringComparer.Ordinal);
        var next = today.AddDays(1);

        // A mix made before the families no longer stands for its number once a mix has one, as on Home. Until then it keeps to the family most of its
        // artists play, none when they play several: no kind of music comes into it by default.
        var last = EditionData.LastMixes(connection, next);
        var aware = last.Values.Any(m => m.Family is not null);
        var mixes = last.Where(m => m.Value.Family is not null || !aware).OrderBy(m => m.Key)
            .Select(m => (Slot: m.Key, Artists: m.Value.Artists.Where(data.Nodes.ContainsKey).ToArray(), m.Value.Family)).Where(m => m.Artists.Length > 0)
            .Select(m => (m.Slot, m.Artists, Family: m.Family ?? GenreFamilies.OfArtists(m.Artists.Select(id => data.Nodes[id]), kinds))).ToList();
        var shares = mixes.Count == 0 ? new Dictionary<long, double[]>()
            : Memberships(data, mixes.Select(m => (m.Slot, (IReadOnlyCollection<long>)m.Artists, m.Family)).ToList(), EditionData.LastFacets(connection, next, data.Sounds), families);
        var tracks = data.Pool.Where(t => t.ArtistIds.Count > 0).CountBy(t => t.ArtistIds[0]).ToDictionary();
        var parts = new List<(Dictionary<string, double> Seeds, double Size)>();
        for (var i = 0; i < mixes.Count; i++)
        {
            var liked = mixes[i].Artists.Where(id => taste.GetValueOrDefault(data.Nodes[id]) > 0).ToArray();

            // A mix of artists nobody has liked yet starts from them by the number of their tracks, with the equal share only.
            var weights = liked.Length > 0 ? liked.Select(id => (Id: id, Weight: taste[data.Nodes[id]]))
                : mixes[i].Artists.Select(id => (Id: id, Weight: (double)tracks.GetValueOrDefault(id)));
            var seeds = new Dictionary<string, double>(StringComparer.Ordinal);
            foreach (var (id, weight) in weights)
            {
                seeds[data.Nodes[id]] = seeds.GetValueOrDefault(data.Nodes[id]) + weight * shares[id][i];
            }

            parts.Add((seeds, liked.Sum(id => shares[id][i])));
        }

        var members = new Dictionary<string, double[]>(StringComparer.Ordinal);
        foreach (var (id, share) in shares)
        {
            var node = members.TryGetValue(data.Nodes[id], out var known) ? known : members[data.Nodes[id]] = new double[mixes.Count];
            for (var i = 0; i < share.Length; i++)
            {
                node[i] += share[i];
            }
        }

        // A mix without seeds finds nothing: its share goes to the others.
        var kept = parts.Select((p, i) => (p.Seeds, p.Size, Mix: i)).Where(p => p.Seeds.Values.Sum() > 0).ToList();
        var found = new Mixes(members, [.. mixes.Select(m => m.Family)]);
        if (kept.Count == 0)
        {
            return ([new Part(all, 1, null, RadioPart)], found);
        }

        var total = kept.Sum(p => p.Size);
        return ([.. kept.Select(p => new Part(p.Seeds, (1 - WholeShare) * (EqualShare / kept.Count + (total > 0 ? (1 - EqualShare) * p.Size / total : EqualShare / kept.Count)), p.Mix,
                FormattableString.Invariant($"mix{mixes[p.Mix].Slot}"))),
            new Part(all, WholeShare, null, RadioPart)], found);
    }

    // How much of every artist of the mixes belongs to each mix, by its node, and the family of every mix.
    private sealed record Mixes(Dictionary<string, double[]> Members, GenreFamily[] Families);

    // The mixes a track of an artist outside the collection would come into, as the mixes take them: only the ones of the family its neighbours in the
    // collection play, or the styles it would be stored with, then by the connections of the artist.
    private static IReadOnlyList<int> Destinations(ArtistGraph graph, string node, Mixes mixes, IReadOnlyDictionary<string, Dictionary<GenreFamily, double>> kinds,
        IReadOnlyList<string> styles)
    {
        var family = GenreFamilies.OfNeighbours(graph, node, kinds) is var neighbours && neighbours != GenreFamily.Unknown ? neighbours
            : GenreFamilies.OfRecording(styles, null) ?? GenreFamily.Unknown;
        var links = new double[mixes.Families.Length];
        foreach (var neighbour in graph.Neighbours(node))
        {
            if (mixes.Members.TryGetValue(neighbour.Node, out var share))
            {
                for (var i = 0; i < share.Length; i++)
                {
                    links[i] += mixes.Families[i] == family ? neighbour.Strength * share[i] : 0;
                }
            }
        }

        return EditionGenerators.Destinations(links);
    }

    // How much of each artist belongs to each mix: by its tracks of the family of the mix, an analysed one where it sounds among the mixes of its family
    // made by the sound, the others in equal parts between the mixes of their family that hold the artist and were not made by the sound; when none of
    // its tracks tells, in equal parts between the mixes that hold it. An artist with a few tracks in the mix of another taste does not pull its search
    // towards its own.
    private static Dictionary<long, double[]> Memberships(RankingData data, IReadOnlyList<(int Slot, IReadOnlyCollection<long> Artists, GenreFamily Family)> mixes,
        IReadOnlyDictionary<int, (float[] Center, GenreFamily? Family)> facets, IReadOnlyDictionary<long, GenreFamily> families)
    {
        var counts = new Dictionary<long, double[]>();
        foreach (var track in data.Pool.Where(t => t.ArtistIds.Count > 0))
        {
            var artist = track.ArtistIds[0];
            var family = families.GetValueOrDefault(track.RecordingId);
            var heard = Enumerable.Range(0, mixes.Count).Where(i => mixes[i].Family == family && facets.ContainsKey(mixes[i].Slot)).ToArray();
            int[] into = track.Sound is { } sound && heard.Length > 0 ? [heard[FacetClusters.Nearest(sound.Vector, [.. heard.Select(i => facets[mixes[i].Slot].Center)]).Group]]
                : [.. Enumerable.Range(0, mixes.Count).Where(i => mixes[i].Family == family && !facets.ContainsKey(mixes[i].Slot) && mixes[i].Artists.Contains(artist))];
            if (into.Length > 0)
            {
                var own = counts.TryGetValue(artist, out var known) ? known : counts[artist] = new double[mixes.Count];
                foreach (var i in into)
                {
                    own[i] += 1.0 / into.Length;
                }
            }
        }

        var result = new Dictionary<long, double[]>();
        foreach (var id in mixes.SelectMany(m => m.Artists).Distinct())
        {
            var holds = mixes.Select(m => m.Artists.Contains(id)).ToArray();
            var told = counts.GetValueOrDefault(id) is { } own && own.Where((n, i) => holds[i] && n > 0).Any() ? own.Select((n, i) => holds[i] ? n : 0).ToArray()
                : holds.Select(h => h ? 1.0 : 0).ToArray();
            var sum = told.Sum();
            result[id] = told.Select(n => n / sum).ToArray();
        }

        return result;
    }

    /// <summary>
    /// Takes the candidates of the parts in turn: the next place goes to the part that is furthest behind its share. What a part cannot use goes to the
    /// others, and a candidate two parts want counts for the one that took it first. The candidates of a part are read only as far as they are needed.
    /// </summary>
    /// <typeparam name="T">
    /// The candidate.
    /// </typeparam>
    /// <param name="parts">
    /// The candidates of each part, best first, and its share.
    /// </param>
    /// <param name="key">
    /// What makes two candidates the same.
    /// </param>
    /// <param name="count">
    /// How many to take.
    /// </param>
    /// <param name="already">
    /// How many each part has had before, when the sharing goes on.
    /// </param>
    /// <returns>
    /// The chosen ones in the order they were taken, each with the number of its part.
    /// </returns>
    internal static List<(T Item, int Part)> Share<T>(IReadOnlyList<(IEnumerable<T> Candidates, double Share)> parts, Func<T, string> key, int count,
        IReadOnlyList<int>? already = null)
    {
        var result = new List<(T, int)>();
        var taken = new HashSet<string>(StringComparer.Ordinal);
        var readers = parts.Select(p => p.Candidates.GetEnumerator()).ToArray();
        var (ready, got) = (new bool[parts.Count], already?.ToArray() ?? new int[parts.Count]);
        try
        {
            while (result.Count < count)
            {
                var part = -1;
                for (var i = 0; i < parts.Count; i++)
                {
                    if (parts[i].Share > 0 && Next(i) && (part < 0 || (got[i] + 1) / parts[i].Share < (got[part] + 1) / parts[part].Share))
                    {
                        part = i;
                    }
                }

                if (part < 0)
                {
                    break;
                }

                var chosen = readers[part].Current;
                (ready[part], got[part]) = (false, got[part] + 1);
                taken.Add(key(chosen));
                result.Add((chosen, part));
            }
        }
        finally
        {
            foreach (var reader in readers)
            {
                reader.Dispose();
            }
        }

        return result;

        // Whether the part has a candidate nobody has taken at hand.
        bool Next(int i)
        {
            while (!ready[i] || taken.Contains(key(readers[i].Current)))
            {
                if (!readers[i].MoveNext())
                {
                    ready[i] = false;
                    return false;
                }

                ready[i] = true;
            }

            return true;
        }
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

    private Task<int> StoreAsync(Artist artist, IReadOnlyList<PoolTrack> tracks, Plan plan, Dictionary<long, int> artists, CancellationToken token) => _writer.ExecuteAsync(c =>
    {
        var now = Now;
        var num = NetworkTrackTable.ArtistNum(c, artist.Name, artist.Mbid);
        c.Execute("INSERT INTO network_search VALUES (@num, @now) ON CONFLICT (artist_num) DO UPDATE SET asked_at = excluded.asked_at", ("@num", num), ("@now", now));

        // Also when the pool knows the artist by another name.
        artists[num] = artist.Part;
        var (free, yielding) = Room(c, plan, artists, artist.Part);
        var added = 0;
        foreach (var track in tracks)
        {
            if (added < free + yielding.Count && NetworkTrackTable.Add(c, track, num, now))
            {
                added++;
            }
        }

        // The pool keeps its size: what gives way leaves it in its order.
        foreach (var old in yielding.Take(added - free))
        {
            c.Execute("UPDATE network_track SET pooled = 0 WHERE num = @num", ("@num", old));
        }

        return added;
    }, token);

    /// <summary>
    /// The room a part has in the pool: the free places, and what gives way to it in a full pool. First the candidates of artists the search no longer
    /// looks for; then, while the part holds less than its share of the pool, those of the parts that hold more than theirs, the part furthest beyond its
    /// share first. A candidate nobody was offered and nobody heard a fragment of gives way first, then the others by the age of their last offer: so the
    /// offers of a part that holds too much do not keep its candidates for ever. A liked or received candidate stays. What gives way keeps its row and
    /// whatever names it, an edition too; it is only no candidate any longer.
    /// </summary>
    /// <param name="connection">
    /// The library.
    /// </param>
    /// <param name="plan">
    /// The parts and their shares.
    /// </param>
    /// <param name="artists">
    /// The part of every artist of the pool by its number; one that is not there belongs to none.
    /// </param>
    /// <param name="part">
    /// The part that needs room.
    /// </param>
    /// <returns>
    /// The free places and the tracks that would give way, in their order.
    /// </returns>
    private static (int Free, List<long> Yielding) Room(SqliteConnection connection, Plan plan, IReadOnlyDictionary<long, int> artists, int part)
    {
        var pool = connection.Query(
            """
            SELECT num, artist_num, liked_at IS NULL AND format_id IS NULL FROM network_track
            WHERE pooled = 1 ORDER BY last_offered_at IS NOT NULL OR sound_vec IS NOT NULL, max(found_at, coalesce(last_offered_at, 0)), num
            """, r => (Num: r.GetInt64(0), Part: artists.GetValueOrDefault(r.GetInt64(1), -1), Spare: r.GetBoolean(2)));
        var held = new int[plan.Shares.Length];
        var spare = plan.Shares.Select(_ => new Queue<long>()).ToArray();
        var yielding = new List<long>();
        foreach (var track in pool)
        {
            if (track.Part >= 0)
            {
                held[track.Part]++;
            }

            if (track.Spare && track.Part < 0)
            {
                yielding.Add(track.Num);
            }
            else if (track.Spare)
            {
                spare[track.Part].Enqueue(track.Num);
            }
        }

        var quota = plan.Shares.Select(s => (int)(s * PoolSize)).ToArray();
        for (var wanted = quota[part] - held[part]; wanted > 0; wanted--)
        {
            var over = Enumerable.Range(0, held.Length).Where(p => p != part && held[p] > quota[p] && spare[p].Count > 0).OrderByDescending(p => held[p] - quota[p])
                .DefaultIfEmpty(-1).First();
            if (over < 0)
            {
                break;
            }

            yielding.Add(spare[over].Dequeue());
            held[over]--;
        }

        return (PoolSize - pool.Count, yielding);
    }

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
                SELECT -num FROM (SELECT num, sound_model, sound_vec, sound_styles, row_number() OVER (PARTITION BY artist_num ORDER BY num) place FROM network_track WHERE pooled = 1)
                WHERE sound_model IS NOT @model OR (sound_vec IS NOT NULL AND sound_styles IS NULL)
                ORDER BY sound_model IS @model, place, num LIMIT @most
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
            var order = waiting.Select((id, i) => (id, i)).ToDictionary(p => p.id, p => p.i);
            foreach (var track in (await _writer.Database.ReadAsync(c => NetworkTrackTable.Read(c, waiting), token).ConfigureAwait(false)).OrderBy(t => order[t.TrackId]))
            {
                Check(token);
                if (sound.IsHot || _clock.GetElapsedTime(started) >= Portion || track.Copy is not { } copy)
                {
                    break;
                }

                var (outcome, vector, styles) = await ear.HearAsync(copy, intent, ReserveAsync, token).ConfigureAwait(false);
                if (outcome is HearOutcome.Refused or HearOutcome.NoModel)
                {
                    break;
                }

                if (outcome != HearOutcome.Heard)
                {
                    Check(token);
                }

                // A track without a fragment is not asked for again by this model. The styles heard in it tell its kind of music better than its artist does:
                // a track heard before they were kept is heard once more after the new ones, and when that fails it keeps its vector without them.
                await _writer.ExecuteAsync(c => c.Execute(
                    """
                    UPDATE network_track SET sound_model = @model,
                        sound_vec = CASE WHEN @vector IS NULL AND sound_model IS @model THEN sound_vec ELSE @vector END,
                        sound_styles = CASE WHEN @vector IS NOT NULL THEN @styles WHEN sound_model IS @model AND sound_vec IS NOT NULL THEN '[]' END
                    WHERE num = -@id
                    """,
                    ("@model", sound.Model), ("@vector", vector is null ? null : SoundMath.Pack(vector)),
                    ("@styles", vector is null ? null : SoundStore.WriteStyles(styles ?? [])), ("@id", track.TrackId)), token).ConfigureAwait(false);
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
