using Microsoft.Extensions.Logging;
using PocketMusic.Core.Library.Favorites;
using PocketMusic.Core.Playback;
using PocketMusic.Core.Playback.Journal;
using PocketMusic.Core.Recommendations.Control;
using PocketMusic.Core.Recommendations.Evaluation;
using PocketMusic.Core.Recommendations.Ranking;
using PocketMusic.Core.Settings;

namespace PocketMusic.Core.Recommendations.Endless;

/// <summary>
/// Keeps an endless queue going: three tracks ahead of a radio and the section «Автопродолжение» after the end of a queue. Everything it needs
/// stands in the queue itself, so it goes on after the process was unloaded and while no screen is open. Never asks the network.
/// </summary>
public sealed class EndlessQueue : IDisposable
{
    /// <summary>
    /// How many tracks of a radio stand after the current one.
    /// </summary>
    public const int RadioAhead = 3;

    /// <summary>
    /// How many tracks «Автопродолжение» shows.
    /// </summary>
    public const int AutoplayAhead = 10;

    private const int AutoplayLow = 5;
    private const int AutoplayBase = 3;
    private const int RememberedHistory = 50;

    private readonly IPlaybackService _playback;
    private readonly RecommendationService _recommendations;
    private readonly ExposureLog _exposures;
    private readonly TasteReactions _reactions;
    private readonly ISettingsStore _settings;
    private readonly ILogger<EndlessQueue> _logger;
    private readonly IFavoritesService? _favorites;
    private readonly ListeningJournal? _journal;
    private readonly NetworkTracks.INetworkTrackAccess? _network;
    private readonly Lock _lock = new();
    private readonly Dictionary<string, (string Id, int Next)> _lists = new(StringComparer.Ordinal);
    private int _starting;
    private bool _started, _running, _again, _rebuild;
    private long _skips;
    private long? _entry;
    private RadioSeed? _seed;
    private long? _exhausted;
    private string? _autoplayBase;
    private long? _prepared;
    private (long Revision, bool Replace, IReadOnlySet<long> Exposures)? _sent;

    /// <summary>
    /// Creates the feeder; <see cref="Start"/> makes it follow the queue.
    /// </summary>
    /// <param name="playback">
    /// The playback.
    /// </param>
    /// <param name="recommendations">
    /// Chooses the tracks.
    /// </param>
    /// <param name="exposures">
    /// The journal of shown recommendations.
    /// </param>
    /// <param name="reactions">
    /// Tells when the owner reacted.
    /// </param>
    /// <param name="settings">
    /// The slider «Знакомое и новое».
    /// </param>
    /// <param name="logger">
    /// The log.
    /// </param>
    /// <param name="favorites">
    /// Tells when a ♥ was given.
    /// </param>
    /// <param name="journal">
    /// The listening journal: a skip counts once it is written there.
    /// </param>
    /// <param name="network">
    /// Tells when network tracks may play again, or no longer.
    /// </param>
    public EndlessQueue(IPlaybackService playback, RecommendationService recommendations, ExposureLog exposures, TasteReactions reactions, ISettingsStore settings,
        ILogger<EndlessQueue> logger, IFavoritesService? favorites = null, ListeningJournal? journal = null, NetworkTracks.INetworkTrackAccess? network = null)
    {
        _playback = playback;
        _recommendations = recommendations;
        _exposures = exposures;
        _reactions = reactions;
        _settings = settings;
        _logger = logger;
        _favorites = favorites;
        _journal = journal;
        _network = network;
    }

    /// <summary>
    /// Raised when a radio has nothing to go on with: the current track plays to its end.
    /// </summary>
    public event Action? Ended;

    /// <summary>
    /// The work in progress, for the tests.
    /// </summary>
    internal Task Pending { get; private set; } = Task.CompletedTask;

    /// <summary>
    /// Begins to follow the queue.
    /// </summary>
    public void Start()
    {
        if (_started)
        {
            return;
        }

        _started = true;
        _skips = _playback.State.Skips;
        _entry = _playback.State.Queue.Current?.EntryId;
        _seed = RadioSeed.Of(_playback.State.Queue.Source);
        _playback.StateChanged += OnState;
        _reactions.Changed += OnTaste;
        _settings.Changed += OnSetting;
        if (_favorites is not null)
        {
            _favorites.Changed += OnFavorite;
        }

        if (_network is not null)
        {
            _network.Changed += OnNetwork;
        }

        Pump(rebuild: false);
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (!_started)
        {
            return;
        }

        _started = false;
        _playback.StateChanged -= OnState;
        _reactions.Changed -= OnTaste;
        _settings.Changed -= OnSetting;
        if (_network is not null)
        {
            _network.Changed -= OnNetwork;
        }

        if (_favorites is not null)
        {
            _favorites.Changed -= OnFavorite;
        }
    }

    /// <summary>
    /// Starts a radio. Reads only the phone.
    /// </summary>
    /// <param name="seed">
    /// What it starts from.
    /// </param>
    /// <param name="title">
    /// The name shown in «Играет из».
    /// </param>
    /// <param name="cancellationToken">
    /// Gives up before the queue is changed.
    /// </param>
    /// <returns>
    /// <see cref="RecommendationOutcome.Ready"/> when it plays, otherwise why it does not: the queue stays as it was.
    /// </returns>
    public Task<RecommendationOutcome> PlayAsync(RadioSeed seed, string title, CancellationToken cancellationToken = default) => PlayAsync(seed, title, goesOn: false, cancellationToken);

    /// <summary>
    /// Starts a radio, or goes on with one of an earlier day. Reads only the phone.
    /// </summary>
    /// <param name="seed">
    /// What it starts from.
    /// </param>
    /// <param name="title">
    /// The name shown in «Играет из».
    /// </param>
    /// <param name="goesOn">
    /// Whether the owner chose the radio and not the track it starts from: a track disliked since does not begin it then.
    /// </param>
    /// <param name="cancellationToken">
    /// Gives up before the queue is changed.
    /// </param>
    /// <param name="choice">
    /// The number of the press (<see cref="QueueContext.Choice" />).
    /// </param>
    /// <returns>
    /// <see cref="RecommendationOutcome.Ready"/> when it plays, otherwise why it does not: the queue stays as it was.
    /// </returns>
    public async Task<RecommendationOutcome> PlayAsync(RadioSeed seed, string title, bool goesOn, CancellationToken cancellationToken = default, long? choice = null)
    {
        var withSeed = !(goesOn && seed.Kind == RadioSeedKind.Track && await _reactions.GivenAsync(seed.Id, cancellationToken).ConfigureAwait(false) is { Reaction: TasteReaction.LessLike });
        var (outcome, queue) = await ComposeAsync(seed, title, withSeed, cancellationToken).ConfigureAwait(false);
        if (queue is not null)
        {
            await _playback.PlayContext(queue with { Choice = choice }).ConfigureAwait(false);
        }

        return outcome;
    }

    /// <summary>
    /// Takes the mood off «Моё радио»: the track that sounds goes on, and the next ones are chosen from everything.
    /// </summary>
    /// <param name="title">
    /// The name shown in «Играет из» from now on.
    /// </param>
    /// <returns>
    /// <see langword="false"/> when the queue cannot change now, under a preview or a station. Without a mood nothing changes.
    /// </returns>
    public async Task<bool> ClearMoodAsync(string title)
    {
        if (_playback.State is { Preview: not null } or { Radio: not null })
        {
            // The queue waits under a preview or a station and takes nothing meanwhile.
            return false;
        }

        var queue = _playback.State.Queue;
        if (RadioSeed.Of(queue.Source)?.Mood is not null && queue.Current is { } current)
        {
            await _playback.Refill(new QueueRefill(QueuePart.Source, queue.Source, current.EntryId, [], false) { NextSource = RadioSeed.MyRadio.ToSource(title) }).ConfigureAwait(false);
        }

        return true;
    }

    /// <summary>
    /// Chooses the first tracks of a radio and leaves starting them to the caller. Reads only the phone.
    /// </summary>
    /// <param name="seed">
    /// What it starts from.
    /// </param>
    /// <param name="title">
    /// The name shown in «Играет из».
    /// </param>
    /// <param name="cancellationToken">
    /// Gives up before anything is recorded.
    /// </param>
    /// <returns>
    /// The queue with <see cref="RecommendationOutcome.Ready"/>, otherwise why there is none.
    /// </returns>
    public Task<(RecommendationOutcome Outcome, QueueContext? Queue)> ComposeAsync(RadioSeed seed, string title, CancellationToken cancellationToken = default) =>
        ComposeAsync(seed, title, withSeed: true, cancellationToken);

    private async Task<(RecommendationOutcome Outcome, QueueContext? Queue)> ComposeAsync(RadioSeed seed, string title, bool withSeed, CancellationToken cancellationToken)
    {
        // «Радио по треку» begins with the track itself, which the owner chose; every other radio with what the app chooses.
        var own = seed.Kind == RadioSeedKind.Track && withSeed;
        var result = await AskAsync(new RecommendationRequest(seed.Surface, own ? RadioAhead : RadioAhead + 1)
        {
            Seed = seed,
            Except = own ? [seed.Id] : [],
            PreviousTrackId = own ? seed.Id : null,
            Starts = !own,
            Recent = own ? [0] : [],
            Route = Route,
        }, cancellationToken).ConfigureAwait(false);
        own &= result.Source?.ContainsKey(seed.Id) != false;
        if (result.Tracks.Count == 0 && !(own && result.Outcome == RecommendationOutcome.OnlySameArtist))
        {
            return (result.Outcome == RecommendationOutcome.Ready ? RecommendationOutcome.NoCandidates : result.Outcome, null);
        }

        Forget(seed.Surface);
        var (list, rows, ids) = await RecordAsync(seed.Surface, result, cancellationToken).ConfigureAwait(false);
        var tracks = result.Tracks.Select(t => t.Track.TrackId);
        return (RecommendationOutcome.Ready, new QueueContext(seed.ToSource(title), own ? [seed.Id, .. tracks] : tracks.ToArray(), ExposureIds: own ? [0, .. ids] : ids,
            ListId: list, ListRows: own ? [-1, .. rows] : rows, Order: own ? QueueOrder.Seeded : QueueOrder.App));
    }

    /// <summary>
    /// «Умное перемешивание»: plays a list in a random order with similar tracks of the collection between its own. The list itself does not
    /// change.
    /// </summary>
    /// <param name="source">
    /// The playlist or the album.
    /// </param>
    /// <param name="trackIds">
    /// Its tracks that can play, in their order.
    /// </param>
    /// <param name="random">
    /// The order; a fixed one in the tests.
    /// </param>
    /// <param name="cancellationToken">
    /// Gives up before the queue is changed.
    /// </param>
    /// <returns>
    /// How many tracks were put between.
    /// </returns>
    public async Task<int> PlaySmartShuffleAsync(QueueSource source, IReadOnlyList<long> trackIds, Random? random = null, CancellationToken cancellationToken = default)
    {
        if (trackIds.Count == 0)
        {
            return 0;
        }

        // From every eighth place for the familiar to every third for the new.
        var step = (int)Math.Round(8 - 5 * _settings.Get(RecommendationSettings.Novelty) / 100.0);
        var result = await AskAsync(new RecommendationRequest(RecommendationSurfaces.SmartShuffle, Math.Max(1, trackIds.Count / step))
        {
            SeedTracks = trackIds,
            SeedName = source.Title,
            Except = trackIds,
            Route = Route,
        }, cancellationToken).ConfigureAwait(false);
        if (result.Source is not { Count: > 0 } candidates) return 0;
        var order = Enumerable.Range(0, trackIds.Count).Where(i => candidates.ContainsKey(trackIds[i])).ToArray();
        var places = Math.Max(1, order.Length / step);
        if (result.Tracks.Count > places) result = result with { Tracks = result.Tracks.Take(places).ToArray() };
        order = Diversifier.Shuffle(order, i => candidates[trackIds[i]], result.Tracks, step, random ?? Random.Shared);
        Forget(RecommendationSurfaces.SmartShuffle);
        var (list, rows, ids) = await RecordAsync(RecommendationSurfaces.SmartShuffle, result, cancellationToken).ConfigureAwait(false);
        List<long> tracks = [], exposures = [];
        List<int> indices = [], listRows = [], inserts = [];
        var next = 0;
        for (var i = 0; i < order.Length; i++)
        {
            Add(trackIds[order[i]], 0, order[i], -1);
            if ((i + 1) % step == 0 || i == order.Length - 1 && next == 0)
            {
                if (next < result.Tracks.Count)
                {
                    inserts.Add(tracks.Count);
                    Add(result.Tracks[next].Track.TrackId, ids[next], trackIds.Count + next, rows[next]);
                    next++;
                }
            }
        }

        await _playback.PlayContext(new QueueContext(source, tracks, SourceIndices: indices, ExposureIds: exposures, ListId: next > 0 ? list : null, ListRows: next > 0 ? listRows : null,
            Order: QueueOrder.App, Inserts: inserts)).ConfigureAwait(false);
        return next;

        void Add(long track, long exposure, int index, int row)
        {
            tracks.Add(track);
            exposures.Add(exposure);
            indices.Add(index);
            listRows.Add(row);
        }
    }

    // What the owner starts waits for nothing else: the queue that plays is not continued meanwhile, and a refill that was on its way and took
    // the turn of the same surface does not count as giving up.
    private async Task<RecommendationResult> AskAsync(RecommendationRequest request, CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref _starting);
        try
        {
            while (true)
            {
                try
                {
                    return await _recommendations.RecommendAsync(request, cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && Volatile.Read(ref _starting) == 1)
                {
                }
            }
        }
        finally
        {
            Interlocked.Decrement(ref _starting);
        }
    }

    private void OnState(object? sender, PlaybackState state)
    {
        // The device that plays goes on with its queue by itself.
        if (state.Remote is not null)
        {
            return;
        }

        var entry = state.Queue.Current?.EntryId;
        var skipped = state.Skips != _skips && entry != _entry;
        var seed = RadioSeed.Of(state.Queue.Source);
        var cleared = _seed?.Mood is not null && seed == RadioSeed.MyRadio && entry == _entry;
        _skips = state.Skips;
        _entry = entry;
        _seed = seed;
        var late = IsLate(state.Queue);
        bool waiting;
        lock (_lock)
        {
            waiting = _rebuild && !_running && state.Episode is null && state.Radio is null;
        }

        if (skipped || cleared || late is not null || waiting || Needs(state, false) is not null)
        {
            Pump(skipped || cleared || late == true || waiting);
        }
    }

    // The queue changed while a refill was on its way, so the refill was made for another one and changed nothing: whether it has to be asked
    // for again, and as a replacement or not. A queue with the tracks in it is the answer itself.
    private bool? IsLate(PlaybackQueue queue)
    {
        lock (_lock)
        {
            if (_sent is not { } sent || queue.Revision == sent.Revision)
            {
                return null;
            }

            _sent = null;
            return queue.Upcoming.Any(e => e.Origin?.ExposureId is { } id && sent.Exposures.Contains(id)) ? null : sent.Replace;
        }
    }

    // A radio follows the network after the track that plays; a queue the owner chose does not change.
    private void OnNetwork()
    {
        if (RadioSeed.Of(_playback.State.Queue.Source) is not null)
        {
            Pump(rebuild: true);
        }
    }

    private void OnTaste() => Pump(rebuild: true);

    private void OnFavorite(object? sender, EventArgs e) => Pump(rebuild: true);

    private void OnSetting(string key)
    {
        if (RecommendationSettings.Owns(key))
        {
            Pump(rebuild: true);
        }
    }

    // One refill at a time; what happens meanwhile is looked at once more after it.
    private void Pump(bool rebuild)
    {
        lock (_lock)
        {
            _rebuild |= rebuild;
            if (rebuild)
            {
                _exhausted = null;
            }

            if (_running)
            {
                _again = true;
                return;
            }

            _running = true;
            Pending = Task.Run(RunAsync);
        }
    }

    private async Task RunAsync()
    {
        while (true)
        {
            bool rebuild;
            lock (_lock)
            {
                (rebuild, _rebuild, _again) = (_rebuild, false, false);
            }

            try
            {
                var state = _playback.State;
                if ((state.Episode is not null || state.Radio is not null) && rebuild)
                {
                    // A reaction or a setting while a station plays: the queue is chosen anew once it plays again.
                    lock (_lock)
                    {
                        _rebuild = true;
                    }
                }
                else if (Needs(state, rebuild) is { } need)
                {
                    await FillAsync(need).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException)
            {
                // A newer request of the same surface (a radio started by hand) took its place.
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                _logger.LogWarning(exception, "The queue could not be continued.");
                lock (_lock)
                {
                    _exhausted = _playback.State.Queue.Current?.EntryId;
                }
            }

            lock (_lock)
            {
                if (!_again)
                {
                    _running = false;
                    return;
                }
            }
        }
    }

    private sealed record Need(PlaybackQueue Queue, RadioSeed? Seed, int Count, bool Replace, IReadOnlyList<long> Base, bool OnSkip = false);

    /// <summary>
    /// What the queue lacks, or <see langword="null"/>.
    /// </summary>
    private Need? Needs(PlaybackState state, bool rebuild)
    {
        var queue = state.Queue;
        if (state.Remote is not null)
        {
            return null;
        }

        // A station plays instead of the saved queue: nothing is recommended for it until the queue plays again.
        if (queue.Current is not { } current || queue.StopAfterCurrent || state.Preview is not null || state.Episode is not null || state.Radio is not null || state.QueueFilesMissing || current.EntryId == _exhausted && !rebuild ||
            Volatile.Read(ref _starting) > 0)
        {
            return null;
        }

        if (RadioSeed.Of(queue.Source) is { } seed)
        {
            // What the queue passes over does not come to its turn: more is brought in its place.
            var ahead = queue.Upcoming.Count(e => e.Part == QueuePart.Source && !state.PassedOver.Contains(e.EntryId));

            // A network track that cannot play any more gives its place to the collection before its turn comes.
            rebuild |= queue.Upcoming.Any(e => e.Part == QueuePart.Source && IsBroken(state, e));
            return rebuild ? new Need(queue, seed, RadioAhead, true, []) : ahead < RadioAhead ? new Need(queue, seed, RadioAhead - ahead, false, [])
                : _prepared != queue.Revision ? new Need(queue, seed, RadioAhead, true, [], OnSkip: true) : null;
        }

        if (!queue.Autoplay || queue.Repeat != RepeatMode.Off)
        {
            return null;
        }

        var end = queue.Entries.Where(e => e.Part != QueuePart.Autoplay).TakeLast(AutoplayBase).Select(e => e.TrackId).ToArray();
        if (end.Length == 0)
        {
            return null;
        }

        var waiting = queue.Upcoming.Count(e => e.Part == QueuePart.Autoplay && !state.PassedOver.Contains(e.EntryId));
        var changed = _autoplayBase is { } known && known != Key(end);
        return rebuild || changed ? new Need(queue, null, AutoplayAhead, true, end) : waiting < AutoplayLow ? new Need(queue, null, AutoplayAhead - waiting, false, end) : null;
    }

    private static bool IsBroken(PlaybackState state, QueueEntry entry) =>
        entry.IsNetwork && state.Unavailable.GetValueOrDefault(entry.EntryId, PlaybackIssue.FileMissing) == PlaybackIssue.NetworkUnavailable;

    // The output of this moment: the journal knows only the one of the last listen.
    private EventRoute Route => JournalCodes.MapOutput(_playback.State.Output).Route;

    private static string Key(IReadOnlyList<long> tracks) => string.Join(',', tracks);

    private async Task FillAsync(Need need)
    {
        if (_journal is not null)
        {
            await _journal.FlushAsync().ConfigureAwait(false);
        }

        var part = need.Seed is null ? QueuePart.Autoplay : QueuePart.Source;
        var surface = need.Seed?.Surface ?? RecommendationSurfaces.Autoplay;
        var current = need.Queue.Current!;
        var kept = need.Queue.Upcoming.Where(e => !need.Replace || e.Part != part).ToArray();
        var before = kept.LastOrDefault(e => e.Part <= part) ?? current;
        var sounded = need.Seed is null ? [] : need.Queue.History.TakeLast(RememberedHistory).Append(current).Where(e => e.Part == part).ToArray();
        var broken = need.Seed is null ? [] : need.Queue.Upcoming.Where(e => IsBroken(_playback.State, e)).ToArray();
        var request = new RecommendationRequest(surface, need.Count)
        {
            Route = Route,
            Seed = need.Seed,
            SeedTracks = need.Seed is null ? need.Base : null,
            Starts = need.Seed is null && current.Part != QueuePart.Autoplay && !kept.Any(e => e.Part == QueuePart.Autoplay),
            Except = need.Queue.History.TakeLast(RememberedHistory).Append(current).Concat(kept).Concat(broken).Select(e => e.TrackId).Distinct().ToArray(),
            Recent = [.. sounded.Concat(kept.Where(e => e.Part == part)).Select(e => e.EffectiveOrigin.ExposureId ?? 0)],
            Session = need.Seed is null
                ? need.Queue.History.Append(current).Concat(kept).TakeLast(Diversifier.ArtistGap + 1).Select(e => e.TrackId).ToArray()
                : sounded.Concat(kept.Where(e => e.Part == part)).Select(e => e.TrackId).ToArray(),
            SessionLists = sounded.Select(e => e.EffectiveOrigin.ListId).OfType<string>().Distinct(StringComparer.Ordinal).ToArray(),
            PreviousTrackId = before.TrackId,
            SkippedTrackId = need.OnSkip ? current.TrackId : null,
        };
        var result = await _recommendations.RecommendAsync(request).ConfigureAwait(false);
        if (result.Tracks.Count < need.Count && need.Queue.CurrentIndex > 0)
        {
            // A small collection has come round: what played so long ago that it has rested may play again.
            result = await _recommendations.RecommendAsync(request with { Except = kept.Append(current).Concat(broken).Select(e => e.TrackId).Distinct().ToArray() }).ConfigureAwait(false);
        }

        if (need.OnSkip)
        {
            await PrepareAsync(need, surface, result).ConfigureAwait(false);
            return;
        }

        if (need.Seed is null)
        {
            _autoplayBase = Key(need.Base);
        }

        if (result.Tracks.Count < need.Count)
        {
            // Asked again when another track plays: by then something may have rested.
            lock (_lock)
            {
                _exhausted = current.EntryId;
            }
        }

        if (result.Tracks.Count == 0)
        {
            if (need.Replace)
            {
                await _playback.Refill(new QueueRefill(part, need.Queue.Source, current.EntryId, [], true) { Revision = need.Queue.Revision }).ConfigureAwait(false);
            }

            if (need.Seed is not null && kept.Length == 0)
            {
                Ended?.Invoke();
            }

            return;
        }

        if (_playback.State.Episode is not null || _playback.State.Radio is not null)
        {
            // A station started meanwhile: nothing is shown, so nothing is recorded.
            return;
        }

        if (_playback.State.Queue.Revision != need.Queue.Revision)
        {
            // The queue changed meanwhile: nothing is recorded for tracks that would not be put into it.
            Pump(need.Replace);
            return;
        }

        var (tracks, ids) = await TracksAsync(need, surface, result).ConfigureAwait(false);
        lock (_lock)
        {
            _sent = (need.Queue.Revision, need.Replace, ids.ToHashSet());
        }

        if (_playback.State.Queue.Revision != need.Queue.Revision)
        {
            IsLate(_playback.State.Queue);
            Pump(need.Replace);
            return;
        }

        await _playback.Refill(new QueueRefill(part, need.Queue.Source, current.EntryId, tracks, need.Replace) { Revision = need.Queue.Revision }).ConfigureAwait(false);
    }

    // What follows when the owner skips the track that plays now is chosen ahead, as if the skip had happened: the player gets the successor
    // without waiting for a calculation. After the skip itself the rest is chosen anew.
    private async Task PrepareAsync(Need need, string surface, RecommendationResult result)
    {
        _prepared = need.Queue.Revision;
        if (result.Tracks.Count == 0 || result.Tracks[0].Track.TrackId == need.Queue.Upcoming.First(e => e.Part == QueuePart.Source).TrackId ||
            _playback.State.Queue.Revision != need.Queue.Revision || _playback.State.Episode is not null || _playback.State.Radio is not null)
        {
            return;
        }

        var (tracks, _) = await TracksAsync(need, surface, result).ConfigureAwait(false);
        await _playback.Refill(new QueueRefill(QueuePart.Source, need.Queue.Source, need.Queue.Current!.EntryId, tracks, true) { OnSkip = true }).ConfigureAwait(false);
    }

    private async Task<(RefillTrack[] Tracks, IReadOnlyList<long> Exposures)> TracksAsync(Need need, string surface, RecommendationResult result)
    {
        var (list, rows, ids) = await RecordAsync(surface, result, default).ConfigureAwait(false);
        var id = need.Seed is null ? null : need.Queue.Source?.Id;
        return (result.Tracks.Select((t, i) => new RefillTrack(t.Track.TrackId, new QueueOrigin(surface, id, PlaybackInitiator.Auto, ids[i], list, rows[i]))).ToArray(), ids);
    }

    private void Forget(string surface)
    {
        lock (_lock)
        {
            _lists.Remove(surface);
            _exhausted = null;
            _autoplayBase = null;
        }
    }

    // Positions are never used twice: a track that gave way to another one keeps its row.
    private async Task<(string List, int[] Rows, IReadOnlyList<long> Exposures)> RecordAsync(string surface, RecommendationResult result, CancellationToken cancellationToken)
    {
        (string Id, int Next) list;
        lock (_lock)
        {
            list = _lists.TryGetValue(surface, out var known) ? known : (surface + ":" + Guid.NewGuid().ToString("N"), 0);
            _lists[surface] = (list.Id, list.Next + result.Tracks.Count);
        }

        var ids = result.Tracks.Count == 0 ? []
            : await _exposures.QueuedAsync(list.Id, surface, list.Next, result.Tracks.Select(ExposureEntry.Of).ToArray(), cancellationToken).ConfigureAwait(false);
        return (list.Id, Enumerable.Range(list.Next, result.Tracks.Count).ToArray(), ids);
    }
}
