using System.Globalization;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;
using PocketMusic.Core.Background;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Platform;
using PocketMusic.Core.Recommendations;
using PocketMusic.Core.Settings;

namespace PocketMusic.Core.NetworkTracks;

/// <summary>
/// How a run of <see cref="NetworkStock"/> ended, and when the next one is worth starting.
/// </summary>
/// <param name="Wait">
/// How long to wait at least.
/// </param>
/// <param name="Added">
/// How many tracks have become ready.
/// </param>
public sealed record StockRun(TimeSpan Wait, int Added);

/// <summary>
/// Receives the streams of new tracks before anybody plays them: the tracks outside the collection in the editions of now and of the coming days, then
/// the best candidates of «Моё радио». They stand in the cache of the streams, so playing one, keeping it and clearing the cache work as before. All
/// of it happens only in a <see cref="BackgroundCalm"/>; the screen and the music always win.
/// </summary>
public sealed class NetworkStock
{
    /// <summary>
    /// How many tracks wait for the radio.
    /// </summary>
    public const int RadioTracks = 40;

    /// <summary>
    /// The part of the cache the stock may take; the rest is for what has played.
    /// </summary>
    public const double Share = 0.7;

    /// <summary>
    /// How long to wait when the stock is full.
    /// </summary>
    public static readonly TimeSpan Full = TimeSpan.FromHours(4);

    /// <summary>
    /// How long to wait after a run that ended before its work.
    /// </summary>
    public static readonly TimeSpan GoOn = TimeSpan.FromMinutes(5);

    /// <summary>
    /// How long to wait when the app was on the screen, music played or the phone was warm.
    /// </summary>
    public static readonly TimeSpan Busy = TimeSpan.FromMinutes(15);

    /// <summary>
    /// How long the source is left alone after it has refused several tracks one after another.
    /// </summary>
    public static readonly TimeSpan Rest = TimeSpan.FromHours(6);

    /// <summary>
    /// How long to wait when the phone was too slow to find the addresses: the processor of an app in the background is hardly there.
    /// </summary>
    public static readonly TimeSpan Slow = TimeSpan.FromHours(1);

    // Under the name before this one a slow phone was written down as a refusal of the source.
    internal const string RestKey = "network.stock_rest";

    private const int RadioPerArtist = 2;
    private const int Refusals = 3;
    private const int Delays = 2;
    private const long BytesPerSecond = 160_000 / 8;

    // A recording of an unknown length is taken for a song.
    private const long UnknownMs = 4 * 60_000;
    private const long LongestMs = 15 * 60_000;

    // The system stops a job after about ten minutes.
    private static readonly TimeSpan Portion = TimeSpan.FromMinutes(8);
    private static readonly TimeSpan PoolPortion = TimeSpan.FromMinutes(4);
    private static readonly TimeSpan Pause = TimeSpan.FromSeconds(4);
    private static readonly TimeSpan Address = TimeSpan.FromMinutes(2);

    private readonly LibraryDbWriter _writer;
    private readonly RecommendationService _recommendations;
    private readonly NetworkStreamResolver _streams;
    private readonly INetworkTrackCache _cache;
    private readonly INetworkStockFiller _filler;
    private readonly INetworkTrackAccess _access;
    private readonly NetworkTrackStore _tracks;
    private readonly NetworkTrackKeeper _keeper;
    private readonly BackgroundCalm _calm;
    private readonly ISettingsStore _settings;
    private readonly IAppSettings _state;
    private readonly TimeProvider _clock;
    private readonly ILogger<NetworkStock> _logger;
    private readonly Func<CancellationToken, Task>? _findNew;
    private readonly Func<bool>? _isWarm;
    private readonly SemaphoreSlim _turn = new(1, 1);

    /// <summary>
    /// Creates the stock.
    /// </summary>
    /// <param name="writer">
    /// The library with the editions and the network tracks.
    /// </param>
    /// <param name="recommendations">
    /// Knows what the radio would like.
    /// </param>
    /// <param name="streams">
    /// Finds the addresses.
    /// </param>
    /// <param name="cache">
    /// Holds the streams.
    /// </param>
    /// <param name="filler">
    /// Receives them.
    /// </param>
    /// <param name="access">
    /// Whether streams are allowed.
    /// </param>
    /// <param name="tracks">
    /// Counts the failures of a track.
    /// </param>
    /// <param name="keeper">
    /// Keeps what has played twice, once it is here whole.
    /// </param>
    /// <param name="calm">
    /// When the work may go on.
    /// </param>
    /// <param name="settings">
    /// The limit of the cache.
    /// </param>
    /// <param name="state">
    /// Remembers until when the source is left alone.
    /// </param>
    /// <param name="clock">
    /// The clock.
    /// </param>
    /// <param name="logger">
    /// The log.
    /// </param>
    /// <param name="findNew">
    /// Fills the pool of candidates before the streams are chosen.
    /// </param>
    /// <param name="isWarm">
    /// Whether the phone is warm: then nothing more is received.
    /// </param>
    public NetworkStock(LibraryDbWriter writer, RecommendationService recommendations, NetworkStreamResolver streams, INetworkTrackCache cache, INetworkStockFiller filler,
        INetworkTrackAccess access, NetworkTrackStore tracks, NetworkTrackKeeper keeper, BackgroundCalm calm, ISettingsStore settings, IAppSettings state, TimeProvider clock,
        ILogger<NetworkStock> logger, Func<CancellationToken, Task>? findNew = null, Func<bool>? isWarm = null)
    {
        (_writer, _recommendations, _streams, _cache, _filler, _access, _tracks, _keeper) = (writer, recommendations, streams, cache, filler, access, tracks, keeper);
        (_calm, _settings, _state, _clock, _logger, _findNew, _isWarm) = (calm, settings, state, clock, logger, findNew, isWarm);
    }

    /// <summary>
    /// Makes as many tracks ready as a run has time for.
    /// </summary>
    /// <param name="cancellationToken">
    /// Stops the run; what was received stays.
    /// </param>
    /// <returns>
    /// When to go on.
    /// </returns>
    public async Task<StockRun> RunAsync(CancellationToken cancellationToken)
    {
        if (!_calm.IsCalm || _isWarm?.Invoke() == true)
        {
            return new StockRun(Busy, 0);
        }

        if (_access.Refusal == NetworkTrackRefusal.Off)
        {
            return new StockRun(Full, 0);
        }

        await _turn.WaitAsync(cancellationToken).ConfigureAwait(false);
        var added = 0;
        using var calm = _calm.Begin(cancellationToken);
        try
        {
            var started = _clock.GetTimestamp();
            await _writer.Ready.WaitAsync(calm.Token).ConfigureAwait(false);
            await FindNewAsync(calm.Token).ConfigureAwait(false);
            var plan = await PlanAsync(calm.Token).ConfigureAwait(false);
            _cache.Keep(plan);

            // The owner who asks for new music now does not wait for the next try.
            if (!OwnerRun.IsAsked && Resting() is { } rest)
            {
                return new StockRun(rest, 0);
            }

            var (refused, late) = (0, 0);
            foreach (var id in plan)
            {
                calm.Token.ThrowIfCancellationRequested();
                if (_cache.IsWhole(id))
                {
                    continue;
                }

                if (_isWarm?.Invoke() == true)
                {
                    return new StockRun(Busy, added);
                }

                var left = Portion - _clock.GetElapsedTime(started);
                if (left <= TimeSpan.Zero || await ReceiveAsync(id, left, calm.Token).ConfigureAwait(false) is not { } received)
                {
                    return new StockRun(GoOn, added);
                }

                if (received.Late)
                {
                    if (++late == Delays)
                    {
                        _logger.LogInformation("The addresses take too long to find: the stock goes on later.");
                        return new StockRun(Slow, added);
                    }

                    continue;
                }

                late = 0;
                if (received.Whole)
                {
                    if (added++ == 0 && Resting() is not null)
                    {
                        // The owner has asked during the rest, and the source gives again.
                        _state.Set(RestKey, string.Empty);
                    }
                }

                // A connection that broke in the middle of a stream is no refusal either: what came stays for the next run.
                if (received.Whole || received.Grew)
                {
                    refused = 0;
                }
                else if (++refused == Refusals)
                {
                    _state.Set(RestKey, (_clock.GetUtcNow() + Rest).ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture));
                    _logger.LogInformation("The source refused {Count} tracks one after another: the stock rests.", refused);
                    return new StockRun(Rest, added);
                }

                await Task.Delay(Pause, _clock, calm.Token).ConfigureAwait(false);
            }

            // A replayed track that was not here whole is now.
            await _keeper.KeepReplayedAsync(calm.Token).ConfigureAwait(false);
            return new StockRun(Full, added);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            // The app came to the screen, music began or the network changed.
            return new StockRun(Busy, added);
        }
        finally
        {
            _turn.Release();
            _logger.LogInformation("The stock got {Added} tracks.", added);
        }
    }

    /// <summary>
    /// The tracks that should be ready, the most needed first, as many as the stock has room for.
    /// </summary>
    internal async Task<IReadOnlyList<string>> PlanAsync(CancellationToken token)
    {
        var now = _clock.GetLocalNow();
        var day = NetworkTrackStore.Day(now);
        var week = now.AddDays(-7).ToUnixTimeMilliseconds();
        var wanted = await _writer.Database.ReadAsync(c =>
        {
            var replayed = _settings.Get(NetworkTrackSettings.KeepRelistened) ? NetworkTrackKeeper.Replayed(c).Select(t => t.Id) : [];
            return Lengths(c, replayed, day).Concat(OfEditions(c, now.ToUnixTimeMilliseconds(), week, day)).ToArray();
        }, token).ConfigureAwait(false);
        var radio = await _recommendations.NetworkFavoritesAsync(RadioTracks, RadioPerArtist, token).ConfigureAwait(false);
        var room = (long)(_settings.Get(NetworkTrackSettings.CacheLimit) * 1024L * 1024 * Share);
        var plan = new List<string>();
        foreach (var (id, duration) in wanted.Concat(radio.Select(t => (t.NetworkId!, t.DurationMs))).DistinctBy(t => t.Item1))
        {
            if (duration > LongestMs)
            {
                continue;
            }

            room -= (_cache.IsWhole(id) ? _cache.Length(id) : null) ?? (duration > 0 ? duration : UnknownMs) * BytesPerSecond / 1000;
            if (room < 0)
            {
                break;
            }

            plan.Add(id);
        }

        return plan;
    }

    // The last edition of every list that is out and all that are not yet, row by row: the first tracks of all lists before the second ones.
    private static IReadOnlyList<(string Id, long DurationMs)> OfEditions(SqliteConnection connection, long now, long since, string day) => connection.Query(
        $"""
        SELECT n.id, n.duration_ms FROM generated_issue g JOIN generated_issue_item i ON i.issue_id = g.id JOIN network_track n ON n.id = i.network_track_id {NetworkTrackTable.ArtistJoin}
        WHERE g.visible_utc >= @since AND {Available} AND (g.visible_utc > @now OR NOT EXISTS (
            SELECT 1 FROM generated_issue later WHERE later.generator = g.generator AND later.slot = g.slot AND later.visible_utc <= @now AND later.visible_utc > g.visible_utc))
        GROUP BY n.id ORDER BY min(i.pos), n.num
        """, r => (r.GetString(0), r.GetInt64(1)), ("@now", now), ("@since", since), ("@day", day));

    private static IReadOnlyList<(string Id, long DurationMs)> Lengths(SqliteConnection connection, IEnumerable<string> ids, string day) => ids.SelectMany(id => connection.Query(
        $"SELECT n.id, n.duration_ms FROM network_track n {NetworkTrackTable.ArtistJoin} WHERE n.id = @id AND {Available}", r => (r.GetString(0), r.GetInt64(1)), ("@id", id), ("@day", day))).ToArray();

    private const string Available = $"n.owned_track_id IS NULL AND NOT {NetworkTrackTable.Never} AND NOT (n.failed_day IS @day AND n.failures >= 2)";

    // The search has its own budget and conditions; however it ends, the streams of what is known already are received.
    private async Task FindNewAsync(CancellationToken token)
    {
        if (_findNew is null)
        {
            return;
        }

        using var portion = new CancellationTokenSource(PoolPortion, _clock);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(token, portion.Token);
        try
        {
            await _findNew(stop.Token).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException && !token.IsCancellationRequested)
        {
            _logger.LogInformation("The search for new tracks ended early ({ErrorType}).", exception.GetType().Name);
        }
    }

    // Null when the time was over first. The source may give a stream hardly faster than it plays: that is no refusal, and the next run goes on from
    // where this one came to. A stream that gives nothing at all ends by its own patience.
    private async Task<(bool Whole, bool Grew, bool Late)?> ReceiveAsync(string id, TimeSpan most, CancellationToken token)
    {
        using var late = new CancellationTokenSource(most, _clock);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(token, late.Token);
        bool received;
        var before = _cache.CachedBytes(id);
        try
        {
            if (await _streams.FindAheadAsync(id, Address, stop.Token).ConfigureAwait(false) is not { } found)
            {
                stop.Token.ThrowIfCancellationRequested();
                return (false, false, true);
            }

            received = found && await _filler.FillAsync(id, stop.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            return null;
        }

        // What fails while the calm ends says nothing about the track.
        token.ThrowIfCancellationRequested();
        var grew = _cache.CachedBytes(id) > before;
        if (!received && !grew)
        {
            await _tracks.FailedAsync(id).ConfigureAwait(false);
        }

        return (received, grew, false);
    }

    private TimeSpan? Resting() => long.TryParse(_state.Get(RestKey), NumberStyles.None, CultureInfo.InvariantCulture, out var until) &&
        DateTimeOffset.FromUnixTimeMilliseconds(until) - _clock.GetUtcNow() is var left && left > TimeSpan.Zero && left <= Rest ? left : null;
}
