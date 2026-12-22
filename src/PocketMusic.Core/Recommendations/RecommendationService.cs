using Microsoft.Extensions.Logging;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.NetworkTracks;
using PocketMusic.Core.Playback.Journal;
using PocketMusic.Core.Recommendations.Control;
using PocketMusic.Core.Recommendations.Endless;
using PocketMusic.Core.Recommendations.Facets;
using PocketMusic.Core.Recommendations.Graph;
using PocketMusic.Core.Recommendations.Ranking;
using PocketMusic.Core.Recommendations.Taste;
using PocketMusic.Core.Settings;

namespace PocketMusic.Core.Recommendations;

/// <summary>
/// What a surface asks for.
/// </summary>
/// <param name="Surface">
/// A code of <see cref="RecommendationSurfaces"/>.
/// </param>
/// <param name="Count">
/// How many tracks it wants.
/// </param>
public sealed record RecommendationRequest(string Surface, int Count)
{
    /// <summary>
    /// The tracks the surface chooses from, or <see langword="null"/> for the whole library.
    /// </summary>
    public IReadOnlySet<long>? Among { get; init; }

    /// <summary>
    /// Tracks that already stand in the list or the queue.
    /// </summary>
    public IReadOnlyCollection<long> Except { get; init; } = [];

    /// <summary>
    /// The tracks of the radio so far, in their order, with the ones that wait in the queue: «Моё радио» counts the parts of the taste over
    /// them.
    /// </summary>
    public IReadOnlyList<long> Session { get; init; } = [];

    /// <summary>
    /// The lists the tracks of the radio that already played were recorded under: what the owner did with them in the session of now moves the
    /// sound the radio looks for.
    /// </summary>
    public IReadOnlyCollection<string> SessionLists { get; init; } = [];

    /// <summary>
    /// The track that plays right before the list.
    /// </summary>
    public long? PreviousTrackId { get; init; }

    /// <summary>
    /// The quota of an artist.
    /// </summary>
    public int PerArtist { get; init; } = int.MaxValue;

    /// <summary>
    /// The quota of an album.
    /// </summary>
    public int PerAlbum { get; init; } = int.MaxValue;

    /// <summary>
    /// The output that plays, or <see langword="null"/> for the last one.
    /// </summary>
    public EventRoute? Route { get; init; }

    /// <summary>
    /// What the tracks are similar to, or <see langword="null"/> (or «Моё радио») for the taste.
    /// </summary>
    public RadioSeed? Seed { get; init; }

    /// <summary>
    /// The tracks of a list or of the end of a queue as a seed.
    /// </summary>
    public IReadOnlyCollection<long>? SeedTracks { get; init; }

    /// <summary>
    /// What the reason names for <see cref="SeedTracks"/>.
    /// </summary>
    public string? SeedName { get; init; }

    /// <summary>
    /// A track to take as skipped at once, though it still plays: what would follow it then.
    /// </summary>
    public long? SkippedTrackId { get; init; }

    /// <summary>
    /// The recorded recommendations of the radio so far, in their order, with the ones that wait in the queue: the share of the new is counted over
    /// the last of them.
    /// </summary>
    public IReadOnlyList<long> Recent { get; init; } = [];

    /// <summary>
    /// The list begins to sound at once: its first track is one of the collection, so that no network is waited for.
    /// </summary>
    public bool Starts { get; init; }

    /// <summary>
    /// The share of the new, 0 to 1, or <see langword="null"/> for the slider.
    /// </summary>
    public double? Novelty { get; init; }
}

/// <summary>
/// Whether a request gave tracks, and if not, why.
/// </summary>
public enum RecommendationOutcome
{
    /// <summary>
    /// There are tracks, perhaps fewer than asked for.
    /// </summary>
    Ready,

    /// <summary>
    /// The library holds nothing the filters allow.
    /// </summary>
    NoCandidates,

    /// <summary>
    /// Everything that is allowed sounded within the last hours: a radio finishes its track and says «Похожие треки закончились».
    /// </summary>
    AllOnCooldown,

    /// <summary>
    /// Only tracks of the artist that plays now are left: the surface waits instead of putting them in a row.
    /// </summary>
    OnlySameArtist,

    /// <summary>
    /// Neither the collection nor the candidates from the network hold anything connected with the seed except its own tracks: «Похожего пока нет».
    /// </summary>
    NothingSimilar,

    /// <summary>
    /// Something similar is known only outside the collection, and network tracks may not play now: «Похожего в коллекции пока нет».
    /// </summary>
    SimilarOnlyInNetwork,
}

/// <summary>
/// The tracks for a surface, with the reason and the score of each.
/// </summary>
/// <param name="Outcome">
/// Why the list is as it is.
/// </param>
/// <param name="Tracks">
/// The tracks in the order they play.
/// </param>
public sealed record RecommendationResult(RecommendationOutcome Outcome, IReadOnlyList<RankedTrack> Tracks)
{
    // A track radio and a smart shuffle also play tracks from the seed itself.
    internal IReadOnlyDictionary<long, TrackCandidate>? Source { get; init; }
}

/// <summary>
/// The one core behind every surface that chooses tracks itself: the filters, the ranking and the simple variety. Works on saved
/// data only and away from the UI thread; the same data give the same list.
/// </summary>
public sealed class RecommendationService(LibraryDbWriter writer, AffinityStore affinities, ArtistGraphStore graph, ISettingsStore settings, TimeProvider clock,
    ILogger<RecommendationService> logger, INetworkTrackAccess? network = null, INetworkTrackCache? cache = null)
{
    // A radio follows the mood of the day; a list for tomorrow rests on the long-term profile.
    private const double MoodNow = 0.5;
    private const double MoodLater = 0.1;

    // A track whose stream is here goes before the others only among so many of the best: being ready says nothing about the taste.
    private const int NearReady = 40;

    private readonly SemaphoreSlim _turn = new(1, 1);
    private readonly Dictionary<string, CancellationTokenSource> _live = new(StringComparer.Ordinal);

    /// <summary>
    /// Chooses the tracks for a surface. A surface that fills the queue needs only its last answer: asking again cancels the
    /// calculation before it.
    /// </summary>
    /// <param name="request">
    /// What the surface wants.
    /// </param>
    /// <param name="cancellationToken">
    /// Cancels the calculation.
    /// </param>
    /// <returns>
    /// The tracks, or the reason there are none.
    /// </returns>
    /// <exception cref="OperationCanceledException">
    /// The caller gave up, or a newer request of the same live surface took the place of this one.
    /// </exception>
    public async Task<RecommendationResult> RecommendAsync(RecommendationRequest request, CancellationToken cancellationToken = default)
    {
        if (!IsLive(request.Surface))
        {
            return await Task.Run(() => CalculateAsync(request, cancellationToken), cancellationToken).ConfigureAwait(false);
        }

        using var own = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        lock (_live)
        {
            if (_live.Remove(request.Surface, out var previous))
            {
                previous.Cancel();
            }

            _live[request.Surface] = own;
        }

        try
        {
            return await Task.Run(() => CalculateAsync(request, own.Token), own.Token).ConfigureAwait(false);
        }
        finally
        {
            lock (_live)
            {
                if (_live.GetValueOrDefault(request.Surface) == own)
                {
                    _live.Remove(request.Surface);
                }
            }
        }
    }

    /// <summary>
    /// Everything the radio could play now, best first, as if nothing had sounded in the last hours: the rest of four hours is not over
    /// at the same moment for every track that is guessed at.
    /// </summary>
    /// <param name="cancellationToken">
    /// Cancels the calculation.
    /// </param>
    /// <returns>
    /// The tracks in the order of their score.
    /// </returns>
    internal async Task<List<RankedTrack>> RankAllAsync(CancellationToken cancellationToken)
    {
        await _turn.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var input = await LoadAsync(null, cancellationToken).ConfigureAwait(false);
            var pool = RecommendationFilter.Apply(input.Data.Pool.Select(t => t with { LastStartedUtc = null }).ToArray(), input.Data.Never, input.Preferences, input.NowUtc, out _);
            return Ranker.Rank(pool, input.Data.Context(input.Profile, input.Graph, input.Preferences.Novelty, MoodNow), cancellationToken);
        }
        finally
        {
            _turn.Release();
        }
    }

    /// <summary>
    /// The tracks outside the collection «Моё радио» would like best, for receiving their streams ahead. Asks the network for nothing.
    /// </summary>
    /// <param name="count">
    /// How many at most.
    /// </param>
    /// <param name="perArtist">
    /// How many of one artist.
    /// </param>
    /// <param name="cancellationToken">
    /// Cancels the calculation.
    /// </param>
    /// <returns>
    /// Their candidates, best first.
    /// </returns>
    internal async Task<IReadOnlyList<TrackCandidate>> NetworkFavoritesAsync(int count, int perArtist, CancellationToken cancellationToken)
    {
        await _turn.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var input = await LoadAsync(null, cancellationToken).ConfigureAwait(false);
            if (input.Preferences.Novelty <= 0 || input.Data.Network.Count == 0)
            {
                return [];
            }

            // Beside the collection, as the radio ranks them; what sounded a moment ago is no worse for the day after.
            var pool = RecommendationFilter.Apply([.. input.Data.Pool, .. input.Data.Network.Select(t => t with { LastStartedUtc = null })], input.Data.Never, input.Preferences, input.NowUtc, out _);
            var artists = new Dictionary<long, int>();
            return Ranker.Rank(pool, input.Data.Context(input.Profile, input.Graph, input.Preferences.Novelty, MoodLater), cancellationToken).Select(t => t.Track)
                .Where(t => t.Network && !t.Heard && (artists[t.ArtistIds[0]] = artists.GetValueOrDefault(t.ArtistIds[0]) + 1) <= perArtist).Take(count).ToArray();
        }
        finally
        {
            _turn.Release();
        }
    }

    private async Task<RecommendationResult> CalculateAsync(RecommendationRequest request, CancellationToken cancellationToken)
    {
        // One calculation at a time: each takes a whole core and the whole library into memory.
        await _turn.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var started = clock.GetTimestamp();
            var input = await LoadAsync(request.Route?.ToCode(), cancellationToken).ConfigureAwait(false);
            var among = request.Seed?.Mood is { } mood
                ? input.Data.Pool.Where(t => t.Sound is { } sound && MoodFilter.Fits(sound, mood) && request.Among?.Contains(t.TrackId) != false).Select(t => t.TrackId).ToHashSet() : request.Among;
            var novelty = request.Novelty ?? input.Preferences.Novelty;

            // Only what was found at night takes part: choosing the tracks of a radio asks the network for nothing.
            var radio = request.Surface is RecommendationSurfaces.MyRadio or RecommendationSurfaces.Radio;
            var refusal = radio && novelty > 0 && network is not null ? network.Refusal : NetworkTrackRefusal.Off;
            var whole = refusal != NetworkTrackRefusal.Off && input.Data.Network.Count > 0 && cache is not null ? cache.Whole() : new HashSet<string>();

            // Without a network only the streams that are here play.
            IReadOnlyList<TrackCandidate> outside = refusal switch
            {
                NetworkTrackRefusal.None => input.Data.Network,
                NetworkTrackRefusal.NoNetwork => input.Data.Network.Where(t => whole.Contains(t.NetworkId!)).ToArray(),
                _ => [],
            };
            var streams = refusal == NetworkTrackRefusal.None;
            IReadOnlyList<TrackCandidate> pool = outside.Count > 0 ? [.. input.Data.Pool, .. outside] : input.Data.Pool;
            var suitable = RecommendationFilter.Suitable(pool, input.Preferences);
            var except = request.Except.ToHashSet();
            var playsSeed = request.Seed is { Kind: RadioSeedKind.Track } trackSeed && request.Session.Count == 0 && except.Contains(trackSeed.Id);
            var source = request.Surface == RecommendationSurfaces.SmartShuffle || playsSeed
                ? pool.Where(t => except.Contains(t.TrackId) && suitable(t)).ToDictionary(t => t.TrackId) : null;
            var skipSeed = request.Seed is { Kind: RadioSeedKind.Track } start && source?.ContainsKey(start.Id) == false;
            var allowed = RecommendationFilter.Apply(pool, input.Data.Never, input.Preferences, input.NowUtc, out var onlyCooldown, among, except, suitable);
            var seed = await SeedAsync(request, cancellationToken).ConfigureAwait(false);

            // A collection of nothing but the seed still may have neighbours outside of it: the seed is looked at before that is told.
            if (allowed.Count == 0 && (onlyCooldown || !radio || seed is null))
            {
                return new RecommendationResult(onlyCooldown ? RecommendationOutcome.AllOnCooldown : RecommendationOutcome.NoCandidates, []) { Source = source };
            }

            var gone = request.SkippedTrackId is { } skipped ? Find(skipped) : null;
            var profile = gone is null ? input.Profile : input.Profile.With(new TasteEvent(gone.RecordingId, TasteSignalKind.EarlySkipAutomatic, input.NowUtc));
            var context = input.Data.Context(profile, input.Graph, novelty, IsLive(request.Surface) ? MoodNow : MoodLater,
                skipped: gone?.RecordingId);
            List<RankedTrack> ranked;
            if (seed is not null)
            {
                var sound = await SoundAsync(seed, request, input, gone?.RecordingId, cancellationToken).ConfigureAwait(false);
                ranked = SeedRanker.Rank(allowed, input.Data.Pool, seed, context, cancellationToken, sound);
                if (!IsEnough(ranked))
                {
                    // Nothing similar now is not nothing similar at all: the rest of four hours may hide it.
                    return new RecommendationResult(IsEnough(Rested(pool)) ? RecommendationOutcome.AllOnCooldown
                        : radio && !streams && input.Data.Network.Count > 0 && IsEnough(Rested([.. input.Data.Pool, .. input.Data.Network])) ? RecommendationOutcome.SimilarOnlyInNetwork
                        : RecommendationOutcome.NothingSimilar, []) { Source = source };
                }

                List<RankedTrack> Rested(IEnumerable<TrackCandidate> tracks) => SeedRanker.Rank(
                    RecommendationFilter.Apply(tracks.Select(t => t with { LastStartedUtc = null }).ToArray(), input.Data.Never, input.Preferences, input.NowUtc, out _, among, except),
                    input.Data.Pool, seed, context, cancellationToken, sound);

                // A radio that has nothing but its own seed is no radio; a list only wants something similar.
                bool IsEnough(List<RankedTrack> similar) => request.Seed is null ? similar.Count > 0 : SeedRanker.HasOthers(similar, seed);
            }
            else
            {
                ranked = Ranker.Rank(allowed, context, cancellationToken);
            }

            if (request.Starts || skipSeed) Ranker.ChooseOpener(ranked, profile);
            var history = request.Session.TakeLast(Diversifier.ArtistGap + 1).ToList();
            if (!skipSeed && request.PreviousTrackId is { } id && history.LastOrDefault() != id) history.Add(id);
            var recent = history.Select(track => Find(track)?.ArtistIds ?? []).ToArray();
            var balance = request.Surface == RecommendationSurfaces.MyRadio && context.Sound is { } taste ? new FacetBalance(taste.Shares, FacetsOf(request.Session, input.Data, taste)) : null;
            var tracks = Diversifier.Arrange(ranked, request.Count, request.PerArtist, request.PerAlbum, null, balance,
                radio ? new NoveltyShare(novelty, skipSeed ? [] : await RecentAsync(request.Recent, cancellationToken).ConfigureAwait(false), request.Starts || skipSeed,
                    ranked.Where(t => t.Track.Network).Take(NearReady).Where(t => whole.Contains(t.Track.NetworkId!)).Select(t => t.Track.TrackId).ToHashSet()) : null, recent);
            if (outside.Count > 0 && tracks.Any(t => t.Track.Network))
            {
                await writer.ExecuteAsync(c => NetworkTrackTable.Offered(c, tracks.Select(t => t.Track.TrackId), input.NowUtc), cancellationToken).ConfigureAwait(false);
            }

            logger.LogInformation("Recommendations for {Surface}: {Count} of {Allowed} tracks in {Milliseconds:F0} ms.", request.Surface, tracks.Count, allowed.Count,
                clock.GetElapsedTime(started).TotalMilliseconds);
            return new RecommendationResult(tracks.Count == 0 && request.Count > 0 ? RecommendationOutcome.OnlySameArtist : RecommendationOutcome.Ready, tracks) { Source = source };

            TrackCandidate? Find(long trackId) => (NetworkTrackIds.IsNetwork(trackId) ? input.Data.Network : input.Data.Pool).FirstOrDefault(t => t.TrackId == trackId);
        }
        finally
        {
            _turn.Release();
        }
    }

    // Whether each of the last tracks of the radio was new when it was chosen: by now it has sounded.
    private async Task<IReadOnlyList<(bool New, bool Network)>> RecentAsync(IReadOnlyList<long> exposures, CancellationToken cancellationToken)
    {
        var last = exposures.TakeLast(NoveltyShare.Window - 1).ToArray();
        if (last.Length == 0)
        {
            return [];
        }

        var (list, parameters) = Sql.InList(last);
        var known = (await writer.Database.ReadAsync(c => c.Query(
            $"SELECT id, coalesce(json_extract(components_json, '$.Novelty'), 0) > 0, candidate_source = 'network' FROM exposure WHERE id IN {list}",
            r => (Id: r.GetInt64(0), New: r.GetBoolean(1), Network: r.GetBoolean(2)), parameters), cancellationToken).ConfigureAwait(false)).ToDictionary(e => e.Id, e => (e.New, e.Network));
        return last.Select(id => known.GetValueOrDefault(id)).ToArray();
    }

    private async Task<SeedTracks?> SeedAsync(RecommendationRequest request, CancellationToken cancellationToken)
    {
        if (request.SeedTracks is { } tracks)
        {
            return await writer.Database.ReadAsync(c => Endless.SeedTracks.Read(c, tracks, request.SeedName), cancellationToken).ConfigureAwait(false);
        }

        return request.Seed is { Kind: not RadioSeedKind.Taste } seed
            ? await writer.Database.ReadAsync(c => Endless.SeedTracks.Read(c, seed), cancellationToken).ConfigureAwait(false) : null;
    }

    private static IEnumerable<int?> FacetsOf(IReadOnlyList<long> tracks, RankingData data, SoundTaste taste)
    {
        var asked = tracks.ToHashSet();
        var recordings = data.Pool.Where(t => asked.Contains(t.TrackId)).ToDictionary(t => t.TrackId, t => t.RecordingId);
        return tracks.Select(id => recordings.TryGetValue(id, out var recording) ? taste.FacetOf(recording) : null).ToArray();
    }

    private async Task<float[]?> SoundAsync(SeedTracks seed, RecommendationRequest request, Input input, long? skipped, CancellationToken cancellationToken)
    {
        // Until the facets are built the radio is the one of v1.
        if (input.Data.Facets.Count == 0)
        {
            return null;
        }

        var session = request.SessionLists.Count == 0 ? (Accepted: [], Skipped: [])
            : await writer.Database.ReadAsync(c => SeedSound.ReadSession(c, request.SessionLists, input.NowUtc), cancellationToken).ConfigureAwait(false);
        return SeedSound.Find(input.Data.Sounds, seed.RecordingIds, session.Accepted.Where(id => id != skipped), skipped is { } gone ? session.Skipped.Append(gone).Distinct() : session.Skipped);
    }

    private async Task<Input> LoadAsync(string? route, CancellationToken cancellationToken)
    {
        var profile = await affinities.LoadAsync(cancellationToken).ConfigureAwait(false);
        await graph.EnsureFreshAsync(cancellationToken).ConfigureAwait(false);
        var network = graph.NetworkAllowed;
        var now = clock.GetUtcNow();
        var offset = clock.LocalTimeZone.GetUtcOffset(now);
        var (data, artists) = await writer.Database.ReadAsync(
            c => (RankingData.Read(c, now.ToUnixTimeMilliseconds(), offset, route), ArtistGraphStore.Load(c, network)), cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        return new Input(now.ToUnixTimeMilliseconds(), profile, RecommendationSettings.Read(settings), data, artists);
    }

    // These surfaces fill the one queue that plays.
    private static bool IsLive(string surface) => surface is RecommendationSurfaces.MyRadio or RecommendationSurfaces.Radio or RecommendationSurfaces.Autoplay
        or RecommendationSurfaces.SmartShuffle;

    private sealed record Input(long NowUtc, TasteProfile Profile, RecommendationPreferences Preferences, RankingData Data, ArtistGraph Graph);
}
