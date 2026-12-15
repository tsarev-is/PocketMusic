using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;
using PocketMusic.Core.Background;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Metadata;
using PocketMusic.Core.Metadata.Enrichment;
using PocketMusic.Core.Metadata.Outbound;
using PocketMusic.Core.Platform;
using PocketMusic.Core.Recommendations.Evaluation;
using PocketMusic.Core.Recommendations.Explanations;
using PocketMusic.Core.Recommendations.Fragments;
using PocketMusic.Core.Recommendations.Graph;
using PocketMusic.Core.Recommendations.Ranking;
using PocketMusic.Core.Recommendations.Taste;
using PocketMusic.Core.Search.Matching;
using PocketMusic.Core.Search.Online;
using PocketMusic.Core.Search.Text;
using PocketMusic.Core.Sources;

namespace PocketMusic.Core.Recommendations.Editions;

/// <summary>
/// What the shelf «Можно скачать» shows.
/// </summary>
public enum ShelfState
{
    /// <summary>
    /// «Кандидаты "Открытий"» is switched off in «Внешние сервисы».
    /// </summary>
    Off,

    /// <summary>
    /// The candidates of this week were not searched yet: the phone had no Wi-Fi at night.
    /// </summary>
    Waiting,

    /// <summary>
    /// The candidates of this week, perhaps none.
    /// </summary>
    Ready,
}

/// <summary>
/// The shelf «Можно скачать».
/// </summary>
/// <param name="State">
/// What it shows.
/// </param>
/// <param name="Week">
/// The Monday it belongs to.
/// </param>
/// <param name="Offers">
/// The candidates.
/// </param>
public sealed record ShelfView(ShelfState State, DateOnly Week, IReadOnlyList<ReleaseOffer> Offers);

/// <summary>
/// The shelf «Можно скачать» of «Открытия недели»: artists close to the loved ones and new releases of the main styles, all outside the
/// collection, each with a copy whose fragment can be played. Searched once a week, at night on Wi-Fi, with at most three searches for a
/// candidate and thirty in all (operation «Кандидаты "Открытий"»). What counts is every search that goes out, also one a source repeats
/// after an error; each is written down before it is sent. With a sound model the candidates are up to a hundred and are compared with the
/// taste by a fragment of each (<c>DiscoveryShelf.Sound.cs</c>).
/// </summary>
public sealed partial class DiscoveryShelf
{
    /// <summary>
    /// How many candidates the shelf has at most.
    /// </summary>
    public const int Size = 10;

    internal const int Budget = 30;
    internal const int PerCandidate = 3;

    private const string List = RecommendationSurfaces.WeeklyDiscoveries;
    private const string StylePrefix = "style:";
    private const int Styles = 3;
    private const int ReleasesPerStyle = 2;
    private const int QuietDays = 28;
    private const int NightEnd = 6;
    private const double SameArtist = 0.9;

    private readonly LibraryDbWriter _writer;
    private readonly EditionStore _store;
    private readonly AffinityStore _affinities;
    private readonly ArtistGraphStore _graph;
    private readonly ExternalServices _services;
    private readonly IReadOnlyList<ICandidateSource> _sources;
    private readonly IStyleReleases? _styles;
    private readonly INetworkStatus _network;
    private readonly TimeProvider _clock;
    private readonly ILogger<DiscoveryShelf> _logger;
    private readonly IPlayingTracks? _playing;
    private readonly ICandidateSound? _sound;

    /// <summary>
    /// Creates the shelf.
    /// </summary>
    /// <param name="writer">
    /// The writer of the library.
    /// </param>
    /// <param name="store">
    /// Tells that the shelf changed.
    /// </param>
    /// <param name="affinities">
    /// The taste.
    /// </param>
    /// <param name="graph">
    /// The graph of artists.
    /// </param>
    /// <param name="services">
    /// The switches of «Внешние сервисы».
    /// </param>
    /// <param name="sources">
    /// The sources in the order they are asked for a copy.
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
    /// <param name="styles">
    /// The new releases by style.
    /// </param>
    /// <param name="playing">
    /// Holds the requests while music plays.
    /// </param>
    /// <param name="sound">
    /// Tells how the candidates sound.
    /// </param>
    public DiscoveryShelf(LibraryDbWriter writer, EditionStore store, AffinityStore affinities, ArtistGraphStore graph, ExternalServices services,
        IEnumerable<ICandidateSource> sources, INetworkStatus network, TimeProvider clock, ILogger<DiscoveryShelf> logger, IStyleReleases? styles = null,
        IPlayingTracks? playing = null, ICandidateSound? sound = null)
    {
        _writer = writer;
        _store = store;
        _affinities = affinities;
        _graph = graph;
        _services = services;
        _sources = sources.Take(PerCandidate).ToArray();
        _styles = styles;
        _network = network;
        _clock = clock;
        _logger = logger;
        _playing = playing;
        _sound = sound;
    }

    /// <summary>
    /// What the shelf shows now.
    /// </summary>
    /// <param name="shown">
    /// The week of a page that is open already, which keeps it when a new one begins; <see langword="null"/> for the current week.
    /// </param>
    /// <param name="cancellationToken">
    /// Cancels the reading.
    /// </param>
    /// <returns>
    /// The shelf.
    /// </returns>
    public async Task<ShelfView> LoadAsync(DateOnly? shown = null, CancellationToken cancellationToken = default)
    {
        var week = shown ?? EditionSchedule.Due(EditionCatalog.Discoveries, _store.Local);
        if (!_services.IsOperationEnabled(OutboundOperation.DiscoveryCandidates))
        {
            return new ShelfView(ShelfState.Off, week, []);
        }

        await _writer.Ready.WaitAsync(cancellationToken).ConfigureAwait(false);
        await SettleLateAsync(week, cancellationToken).ConfigureAwait(false);
        return await _writer.Database.ReadAsync(c => Search(c, week).Done
            ? new ShelfView(ShelfState.Ready, week, c.Query(
                $"SELECT {EditionStore.OfferColumns} FROM release_offer o WHERE o.list = @list AND o.week = @week AND o.status IN ('offered', 'saved', 'queued') ORDER BY o.pos",
                r => EditionStore.ReadOffer(r), ("@list", List), ("@week", EditionSchedule.Format(week))))
            : new ShelfView(ShelfState.Waiting, week, []), cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Searches for the candidates of the week that are missing.
    /// </summary>
    /// <param name="cancellationToken">
    /// Stops the search; what is found and what is spent stays, and the next run goes on.
    /// </param>
    /// <returns>
    /// <see cref="GraphRefreshOutcome.Deferred"/> when the next night has to go on.
    /// </returns>
    public async Task<GraphRefreshOutcome> RunAsync(CancellationToken cancellationToken)
    {
        if (!_services.IsOperationEnabled(OutboundOperation.DiscoveryCandidates))
        {
            return GraphRefreshOutcome.Disabled;
        }

        await _writer.Ready.WaitAsync(cancellationToken).ConfigureAwait(false);
        var week = EditionSchedule.Format(EditionSchedule.ShelfWeek(_store.Local));
        var search = await _writer.Database.ReadAsync(c => Search(c, week), cancellationToken).ConfigureAwait(false);
        if (search.Done)
        {
            return GraphRefreshOutcome.Done;
        }

        if (await HearsAsync(cancellationToken).ConfigureAwait(false))
        {
            return await RunBySoundAsync(week, search.Spent, cancellationToken).ConfigureAwait(false);
        }

        // The model went away in the middle of the week: what was found with it is the shelf of the graph.
        if (await HasCopiesAsync(week, cancellationToken).ConfigureAwait(false))
        {
            await SettleAsync(week, cancellationToken).ConfigureAwait(false);
            _store.NotifyChanged();
            return GraphRefreshOutcome.Done;
        }

        if (!MayAsk())
        {
            return GraphRefreshOutcome.Deferred;
        }

        var profile = await _affinities.LoadAsync(cancellationToken).ConfigureAwait(false);
        var graph = await _graph.LoadAsync(cancellationToken).ConfigureAwait(false);
        var pool = await _writer.Database.ReadAsync(c => Candidates.Read(c, week, profile, graph, _clock.GetUtcNow(), _clock.LocalTimeZone, Budget), cancellationToken).ConfigureAwait(false);
        await _writer.ExecuteAsync(c => c.Execute("DELETE FROM discovery_search WHERE week < @week", ("@week", week)), cancellationToken).ConfigureAwait(false);
        var run = new Run(this, week, search.Spent, pool.Found, cancellationToken);
        try
        {
            await StylesAsync(run, pool).ConfigureAwait(false);
            foreach (var artist in pool.Artists)
            {
                if (run.Found >= Size || run.Spent >= Budget)
                {
                    break;
                }

                await ArtistAsync(run, artist).ConfigureAwait(false);
            }
        }
        catch (Exception exception) when (exception is OutboundWifiRequiredException or PlaybackDeferredException)
        {
            return GraphRefreshOutcome.Deferred;
        }
        catch (OutboundServiceDisabledException)
        {
            return GraphRefreshOutcome.Disabled;
        }

        // A night on which no source answered is no search; what is left of the budget waits for the next one.
        if (run.Found == 0 && run.Failed > 0 && run.Spent < Budget)
        {
            return GraphRefreshOutcome.Deferred;
        }

        await _writer.ExecuteAsync(c => c.Execute("INSERT INTO discovery_shelf (week, done_at) VALUES (@week, @now) ON CONFLICT (week) DO UPDATE SET done_at = excluded.done_at",
            ("@week", week), ("@now", Now)), cancellationToken).ConfigureAwait(false);
        _logger.LogInformation("The shelf of the week has {Count} candidates after {Searches} searches.", run.Found, run.Spent);
        _store.NotifyChanged();
        return GraphRefreshOutcome.Done;
    }

    private long Now => _clock.GetUtcNow().ToUnixTimeMilliseconds();

    private bool MayAsk(bool sound = false, bool asked = false) => (asked || OwnerRun.IsAsked || (sound ? _store.Local.Hour < SoundNightEnd : _store.Local.Hour is >= EditionSchedule.NightHour and < NightEnd)) &&
        _network is { IsConnected: true, IsUnmetered: true } && _playing is not { IsPlaying: true };

    private static (int Spent, bool Done) Search(SqliteConnection connection, DateOnly week) => Search(connection, EditionSchedule.Format(week));

    private static (int Spent, bool Done) Search(SqliteConnection connection, string week) =>
        connection.Query("SELECT searches, done_at IS NOT NULL FROM discovery_shelf WHERE week = @week", r => (r.GetInt32(0), r.GetBoolean(1)), ("@week", week)).FirstOrDefault();

    // New releases of the main styles come with a track of their own: one request gives several candidates.
    private async Task StylesAsync(Run run, Candidates pool)
    {
        if (_styles is not { IsEnabled: true } styles)
        {
            return;
        }

        foreach (var style in pool.Styles.Take(Styles))
        {
            if (run.Found >= Size || run.Spent >= run.Budget)
            {
                return;
            }

            if (await AskStyleAsync(run, pool, styles, style, ReleasesPerStyle).ConfigureAwait(false) is not { } releases)
            {
                continue;
            }

            foreach (var release in releases)
            {
                await run.OfferAsync(release).ConfigureAwait(false);
            }

            await run.AnsweredAsync().ConfigureAwait(false);
        }
    }

    // One request gives the new releases of a style: one of an artist, and nothing the collection or an earlier shelf has.
    private static async Task<IReadOnlyList<ReleaseOffer>?> AskStyleAsync(Run run, Candidates pool, IStyleReleases styles, string style, int most)
    {
        if (await run.BeginAsync(StylePrefix + style, SourceIds.Bandcamp).ConfigureAwait(false) != Turn.Ask)
        {
            return null;
        }

        IReadOnlyList<StyleRelease> releases;
        try
        {
            releases = await styles.NewReleasesAsync(style, run.Intent, run.Token).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is SourceSearchException or RequestBudgetException)
        {
            run.Missed();
            return null;
        }

        var chosen = releases.Where(r => Suitable(r.Track) && !pool.IsUnwelcome(r.Artist) && !pool.IsOwned(r.Artist, r.Title) && !pool.Offered.Contains(ReleaseOffer.BandcampPrefix + r.Id))
            .DistinctBy(r => TextNormalizer.Normalize(r.Artist)).Take(most).Select(release => new ReleaseOffer(0, ReleaseOffer.BandcampPrefix + release.Id, release.Artist, release.Title)
            {
                Date = release.Date, Url = release.Url, Copy = release.Track, Reason = new Explanation(ExplanationKind.NewInStyle, null, release.Artist, style),
            }).ToArray();
        pool.Offered.UnionWith(chosen.Select(offer => offer.Key));
        return chosen;
    }

    private async Task ArtistAsync(Run run, ReleaseOffer artist)
    {
        if ((await FindCopyAsync(run, artist, original: false).ConfigureAwait(false)).Copy is { } copy)
        {
            await run.OfferAsync(artist with { Copy = copy }).ConfigureAwait(false);
        }
    }

    // Asks the sources one after another. Missing: every one has answered that it has nothing.
    private async Task<(RawResult? Copy, bool Missing)> FindCopyAsync(Run run, ReleaseOffer artist, bool original)
    {
        var everyoneAnswered = true;
        foreach (var source in _sources.Where(s => s.IsEnabled))
        {
            switch (await run.BeginAsync(artist.Key, source.Id).ConfigureAwait(false))
            {
                case Turn.Answered:
                    continue;
                case Turn.Spent:
                    return (null, false);
            }

            try
            {
                var copies = (await source.FindTracksAsync(artist.Artist, run.Intent, run.Token).ConfigureAwait(false)).Where(r =>
                    Suitable(r) && !r.ArtistIsChannel && r.Restriction == SourceRestriction.None && r.StreamAvailable != false && RecordingMatcher.ArtistSimilarity([artist.Artist], r.Artists) >= SameArtist);
                if ((original ? copies.FirstOrDefault(IsOriginal) : copies.FirstOrDefault()) is { } copy)
                {
                    return (copy, false);
                }

                await run.AnsweredAsync().ConfigureAwait(false);
            }
            catch (RequestBudgetException)
            {
                run.Missed();
                return (null, false);
            }
            catch (SourceSearchException exception)
            {
                _logger.LogInformation("{Source} did not answer about a candidate ({Failure}).", source.Id, exception.Failure);
                run.Missed();
                everyoneAnswered = false;
            }
        }

        // Nobody has it: it is not asked about again for a month. A source that did not answer says nothing.
        if (everyoneAnswered)
        {
            await _writer.ExecuteAsync(c => EditionStore.WriteOffer(c, List, artist with { Status = OfferStatus.Missing }, null, 0, Now), run.Token).ConfigureAwait(false);
        }

        return (null, everyoneAnswered);
    }

    // A preview of an unfamiliar artist has no hearts or repeat listens to justify an exception.
    private static bool Suitable(RawResult copy)
    {
        var title = TextNormalizer.Normalize(copy.Title);
        return !RecommendationFilter.Filler(title, copy.Title, copy.DurationMs ?? 0)
            && RecommendationFilter.InstrumentalOf(title, "unknown", copy.Album) is null;
    }

    // A live take or a remix does not tell how the artist sounds.
    private static bool IsOriginal(RawResult copy) => (ResultNormalizer.Normalize(copy).Version &
        (RecordingVersion.Live | RecordingVersion.Remix | RecordingVersion.Cover | RecordingVersion.Karaoke | RecordingVersion.Altered | RecordingVersion.Tribute | RecordingVersion.Lullaby)) == 0;

    // The pages SoundCloud gives its public key on are no searches and carry nothing of the candidate.
    private static bool IsSearch(Uri uri) => uri.IdnHost is not ("soundcloud.com" or "www.soundcloud.com") && !uri.IdnHost.EndsWith(".sndcdn.com", StringComparison.Ordinal);

    private enum Turn
    {
        Ask,

        // The source has answered this question already, in a run that was cut short.
        Answered,

        // The candidate or the week has no request left.
        Spent,
    }

    /// <summary>
    /// The state of one search.
    /// </summary>
    private sealed class Run
    {
        private readonly DiscoveryShelf _shelf;
        private readonly string _week;
        private (string Key, string Source) _question;
        private Exception? _stopped;

        private readonly bool _sound;

        internal Run(DiscoveryShelf shelf, string week, int spent, int found, CancellationToken token, bool sound = false)
        {
            (_shelf, _week, Spent, Found, Token, _sound) = (shelf, week, spent, found, token, sound);
            Intent = OutboundIntent.DiscoveryCandidates(() => shelf._playing is not { IsPlaying: true }, ReserveAsync);

            // The extractor asks this right before its process starts; HTTP requests ask for the reason, too.
            FragmentIntent = OutboundIntent.DiscoveryCandidates(() => shelf.MayAsk(sound), (_, _) =>
            {
                Check();
                return Task.CompletedTask;
            });
        }

        internal OutboundIntent Intent { get; }

        /// <summary>
        /// The searches of the week.
        /// </summary>
        internal int Budget => _sound ? SoundBudget : DiscoveryShelf.Budget;

        /// <summary>
        /// The same operation for the fragments, which are counted on their own.
        /// </summary>
        internal OutboundIntent FragmentIntent { get; }

        internal CancellationToken Token { get; }

        internal int Spent { get; private set; }

        internal int Found { get; private set; }

        internal int Failed { get; private set; }

        internal async Task<Turn> BeginAsync(string key, string source)
        {
            Check();
            _question = (key, source);
            var (asked, answered) = await _shelf._writer.Database.ReadAsync(c => (Asked(c), c.Scalar<long>(
                "SELECT EXISTS (SELECT 1 FROM discovery_search WHERE week = @week AND key = @key AND source = @source AND answered = 1)",
                ("@week", _week), ("@key", key), ("@source", source)) != 0), Token).ConfigureAwait(false);
            return answered ? Turn.Answered : asked >= PerCandidate || Spent >= Budget ? Turn.Spent : Turn.Ask;
        }

        internal Task AnsweredAsync() => _shelf._writer.ExecuteAsync(c => c.Execute(
            """
            INSERT INTO discovery_search (week, key, source, answered) VALUES (@week, @key, @source, 1) ON CONFLICT (week, key, source) DO UPDATE SET answered = 1
            """, ("@week", _week), ("@key", _question.Key), ("@source", _question.Source)), Token);

        // A source reports everything as its own failure: when the run had to stop, that is not one.
        internal void Missed()
        {
            if (_stopped is { } reason)
            {
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(reason);
            }

            Failed++;
        }

        // Both budgets are written before the request goes out: a process killed in the middle has spent it.
        private async Task ReserveAsync(Uri uri, CancellationToken token)
        {
            try
            {
                Check();
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                _stopped = exception;
                throw;
            }

            if (!IsSearch(uri))
            {
                return;
            }

            var reserved = await _shelf._writer.ExecuteAsync(c =>
            {
                if (Search(c, _week).Spent >= Budget || Asked(c) >= PerCandidate)
                {
                    return false;
                }

                c.Execute("INSERT INTO discovery_shelf (week, searches) VALUES (@week, 1) ON CONFLICT (week) DO UPDATE SET searches = searches + 1", ("@week", _week));
                c.Execute(
                    """
                    INSERT INTO discovery_search (week, key, source, attempts) VALUES (@week, @key, @source, 1)
                    ON CONFLICT (week, key, source) DO UPDATE SET attempts = attempts + 1
                    """, ("@week", _week), ("@key", _question.Key), ("@source", _question.Source));
                return true;
            }, token).ConfigureAwait(false);
            if (!reserved)
            {
                throw new RequestBudgetException();
            }

            Spent++;
        }

        // Asked right before every request: the night may have ended, or the phone left the Wi-Fi, since the last one.
        internal void Check()
        {
            Token.ThrowIfCancellationRequested();
            if (_shelf._playing is { IsPlaying: true })
            {
                throw new PlaybackDeferredException();
            }

            if (!_shelf.MayAsk(_sound))
            {
                throw new OutboundWifiRequiredException();
            }

            if (!_shelf._services.IsOperationEnabled(OutboundOperation.DiscoveryCandidates))
            {
                throw new OutboundServiceDisabledException();
            }
        }

        private int Asked(SqliteConnection connection) => connection.Scalar<int>("SELECT coalesce(sum(attempts), 0) FROM discovery_search WHERE week = @week AND key = @key",
            ("@week", _week), ("@key", _question.Key));

        internal async Task OfferAsync(ReleaseOffer offer)
        {
            if (Found >= Size)
            {
                return;
            }

            var position = Found++;
            await _shelf._writer.ExecuteAsync(c => EditionStore.WriteOffer(c, List, offer, _week, position, _shelf.Now), Token).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// What the search may ask about, read from the phone.
    /// </summary>
    private sealed class Candidates
    {
        private HashSet<string> _unwelcome = [];
        private HashSet<(string Artist, string Title)> _owned = [];

        internal IReadOnlyList<ReleaseOffer> Artists { get; private init; } = [];

        internal IReadOnlyList<string> Styles { get; private init; } = [];

        internal HashSet<string> Offered { get; private init; } = [];

        internal int Found { get; private init; }

        /// <summary>
        /// Whether the owner wants nothing of an artist.
        /// </summary>
        internal bool IsUnwelcome(string artist) => _unwelcome.Contains(TextNormalizer.Normalize(artist));

        /// <summary>
        /// Whether the collection has a release. Another release of an artist who is there is news all the same.
        /// </summary>
        internal bool IsOwned(string artist, string title) => _owned.Contains((TextNormalizer.Normalize(artist), TextNormalizer.Normalize(title)));

        internal static Candidates Read(SqliteConnection connection, string week, TasteProfile profile, ArtistGraph graph, DateTimeOffset now, TimeZoneInfo zone, int most)
        {
            var data = RankingData.Read(connection, now.ToUnixTimeMilliseconds(), zone.GetUtcOffset(now));
            var context = data.Context(profile, graph, 1, 0);
            var seeds = Ranker.Seeds(context);
            if (seeds.Count == 0)
            {
                // No taste yet: the artists the collection has most of.
                foreach (var group in data.Pool.Where(t => t.ArtistIds.Count > 0).GroupBy(t => data.Nodes[t.ArtistIds[0]]))
                {
                    seeds[group.Key] = group.Count();
                }
            }

            // Refused, saved and downloaded ones are never offered again; the others after four weeks without an answer.
            var offered = connection.Query(
                "SELECT key FROM release_offer WHERE list = @list AND (status IN ('dismissed', 'saved', 'queued') OR week = @week OR created_at >= @since)", r => r.GetString(0),
                ("@list", List), ("@week", week), ("@since", now.AddDays(-QuietDays).ToUnixTimeMilliseconds())).ToHashSet(StringComparer.Ordinal);
            var names = data.Nodes.Values.Select(node => TextNormalizer.Normalize(data.Names[node])).ToHashSet(StringComparer.Ordinal);
            var own = data.Nodes.Values.ToHashSet(StringComparer.Ordinal);
            // An artist outside the collection the owner excluded from the page of the network is not offered either.
            var refused = connection.Query("SELECT name, mbid FROM network_artist WHERE never_at IS NOT NULL",
                r => (Name: TextNormalizer.Normalize(r.GetString(0)), Node: r.GetStringOrNull(1) is { } mbid ? "mbid:" + mbid : null));
            var refusedNames = refused.Where(r => r.Node is null).Select(r => r.Name).ToHashSet(StringComparer.Ordinal);
            var refusedNodes = refused.Select(r => r.Node).OfType<string>().ToHashSet(StringComparer.Ordinal);
            var artists = graph.Rank(seeds).Where(r => r.Key.StartsWith("mbid:", StringComparison.Ordinal) && !own.Contains(r.Key) && data.Names.ContainsKey(r.Key) &&
                    !names.Contains(TextNormalizer.Normalize(data.Names[r.Key])) && !offered.Contains(r.Key) && !refusedNodes.Contains(r.Key) &&
                    !refusedNames.Contains(TextNormalizer.Normalize(data.Names[r.Key])))
                .OrderByDescending(r => r.Value).ThenBy(r => r.Key, StringComparer.Ordinal).Take(most)
                .Select(r =>
                {
                    var name = data.Names[r.Key];
                    var from = graph.Neighbours(r.Key).Where(n => seeds.ContainsKey(n.Node)).OrderByDescending(n => n.Strength * seeds[n.Node]).FirstOrDefault();
                    return new ReleaseOffer(0, r.Key, name, null)
                    {
                        ArtistMbid = r.Key["mbid:".Length..], Score = r.Value,
                        Reason = from is null ? new Explanation(ExplanationKind.Exploring, null, name) : from.Main.Kind == ArtistEdgeKind.Similar
                            ? new Explanation(ExplanationKind.ListenersAlsoPlay, data.Names[from.Node], name) : new Explanation(ExplanationKind.SimilarTo, data.Names[from.Node], name),
                    };
                }).ToArray();
            var common = data.Pool.SelectMany(t => t.Styles).GroupBy(s => s, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.Count(), StringComparer.Ordinal);
            return new Candidates
            {
                _unwelcome = data.Never.Artists.Where(data.Nodes.ContainsKey).Select(id => TextNormalizer.Normalize(data.Names[data.Nodes[id]]))
                    .Concat(refused.Select(r => r.Name)).ToHashSet(StringComparer.Ordinal),
                _owned = connection.Query(
                    """
                    SELECT DISTINCT a.name, r.title FROM v_track_visible t JOIN release r ON r.id = t.release_id
                    JOIN artist a ON a.id = r.album_artist_id OR a.id IN (SELECT artist_id FROM recording_artist WHERE recording_id = t.recording_id)
                    """, r => (TextNormalizer.Normalize(r.GetString(0)), TextNormalizer.Normalize(r.GetString(1)))).ToHashSet(),
                Artists = artists,
                Styles = common.Keys.Where(s => !data.Never.Styles.Contains(s)).OrderByDescending(s => profile.Style(s) is var style ? (style.Value - 0.5) * Math.Min(style.Weight, 10) : 0)
                    .ThenByDescending(s => common[s]).ThenBy(s => s, StringComparer.Ordinal).Select(s => data.StyleNames.GetValueOrDefault(s, s)).ToArray(),
                Offered = offered,
                Found = connection.Scalar<int>("SELECT count(*) FROM release_offer WHERE list = @list AND week = @week AND status <> 'missing'", ("@list", List), ("@week", week)),
            };
        }
    }
}
