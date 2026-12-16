using Microsoft.Extensions.Logging;

namespace PocketMusic.Core.NetworkTracks;

/// <summary>
/// What the player needs to know and to say about network tracks. Everything is asked and told on the application thread of the player; the
/// events come on any thread.
/// </summary>
public interface INetworkPlayback
{
    /// <summary>
    /// Raised when the setting, the source or the network changed what can play.
    /// </summary>
    event Action? Changed;

    /// <summary>
    /// Raised when the stream of the next track could not be prepared; the argument is its stable ID.
    /// </summary>
    event Action<string>? Unavailable;

    /// <summary>
    /// What stands in the way of every network track now.
    /// </summary>
    NetworkTrackRefusal Refusal { get; }

    /// <summary>
    /// Whether a track can play now.
    /// </summary>
    /// <param name="id">
    /// The stable ID.
    /// </param>
    /// <returns>
    /// <see langword="true"/> when its stream may be opened. Without a network no track begins, also one that is here whole: its row says
    /// «Нужна сеть». The one that plays goes on with what was received.
    /// </returns>
    bool CanPlay(string id);

    /// <summary>
    /// Tells whether the whole stream of the track is on the phone. It asks nothing of the system: a list asks it for every row.
    /// </summary>
    /// <param name="id">
    /// The stable ID.
    /// </param>
    /// <returns>
    /// <see langword="true"/> when the track plays without a network.
    /// </returns>
    bool IsWhole(string id) => CanPlay(id);

    /// <summary>
    /// Takes the track that plays and the one after it: the cache keeps both, and the address of the next one is found.
    /// </summary>
    /// <param name="current">
    /// The stable ID of the track that plays, or <see langword="null"/> for a file.
    /// </param>
    /// <param name="next">
    /// The stable ID of the next track, or <see langword="null"/> for a file or while nothing plays.
    /// </param>
    void Follow(string? current, string? next);

    /// <summary>
    /// Receives the beginning of the next track before the current one ends.
    /// </summary>
    /// <param name="id">
    /// The stable ID.
    /// </param>
    /// <param name="durationMs">
    /// The length of the track, when known.
    /// </param>
    /// <param name="milliseconds">
    /// How much of it.
    /// </param>
    void Prefetch(string id, long? durationMs, long milliseconds);

    /// <summary>
    /// Receives the small gaps of a track that has nearly played to its end (two players read it during a crossfade), so that it is kept without
    /// another download. A track of which much is missing stays as it is.
    /// </summary>
    /// <param name="id">
    /// The stable ID.
    /// </param>
    void Complete(string id);

    /// <summary>
    /// How much of a track is here from its beginning, in milliseconds.
    /// </summary>
    /// <param name="id">
    /// The stable ID.
    /// </param>
    /// <param name="durationMs">
    /// The length of the track, when known.
    /// </param>
    /// <returns>
    /// The milliseconds, as far as the sizes tell them.
    /// </returns>
    long BufferedMs(string id, long? durationMs);

    /// <summary>
    /// Takes note of a stream that broke: the track is not tried again for a while.
    /// </summary>
    /// <param name="id">
    /// The stable ID.
    /// </param>
    void Failed(string id);

    /// <summary>
    /// The track that plays waits for its first sound: the owner pressed «Играть», or it became the current one while nothing sounds. Its
    /// start is measured from the command of the owner.
    /// </summary>
    /// <param name="id">
    /// The stable ID.
    /// </param>
    /// <param name="waited">
    /// How long ago the command of the owner came.
    /// </param>
    void Starting(string id, TimeSpan waited)
    {
    }

    /// <summary>
    /// The owner left the start of the track before it sounded: a pause, or something else plays now.
    /// </summary>
    /// <param name="id">
    /// The stable ID, or the reference of a preview.
    /// </param>
    void Abandoned(string id)
    {
    }

    /// <summary>
    /// The track that plays sounds.
    /// </summary>
    /// <param name="id">
    /// The stable ID, or the reference of a preview.
    /// </param>
    void Sounding(string id)
    {
    }

    /// <summary>
    /// The owner is about to play a track: they opened its menu or touched its row. Its address is asked for ahead, once, while «Новое из сети»
    /// allows it in the current network.
    /// </summary>
    /// <param name="id">
    /// The stable ID.
    /// </param>
    void Intend(string id)
    {
    }
}

/// <summary>
/// Receives the beginning of a stream into the cache.
/// </summary>
public interface INetworkPrefetcher
{
    /// <summary>
    /// Begins to receive; what is here already is not asked for again. Another track takes the place of the one before.
    /// </summary>
    /// <param name="id">
    /// The stable ID.
    /// </param>
    /// <param name="bytes">
    /// How much from the beginning.
    /// </param>
    void Start(string id, long bytes);

    /// <summary>
    /// Streams are not allowed any more: everything that is being received ends at once, for the player too.
    /// </summary>
    void Stop();
}

/// <summary>
/// The network tracks of the player: the rules of the setting and the network, the addresses, the cache and the prefetch together.
/// </summary>
public sealed class NetworkPlayback : INetworkPlayback, IDisposable
{
    // Enough for the best format the selector takes, also when the size of the stream is not known yet.
    private const long BytesPerSecond = 320_000 / 8;

    // A track whose stream broke is left alone for so long, unless the network comes back.
    private static readonly TimeSpan Rest = TimeSpan.FromMinutes(10);

    private readonly INetworkTrackAccess _access;
    private readonly NetworkStreamResolver _streams;
    private readonly INetworkTrackCache _cache;
    private readonly INetworkPrefetcher _prefetcher;
    private readonly NetworkTrackStore _tracks;
    private readonly TimeProvider _clock;
    private readonly ILogger<NetworkPlayback> _logger;
    private readonly NetworkStartTimeline? _timeline;
    private readonly NetworkLoudness? _loudness;
    private readonly Lock _lock = new();
    private readonly Dictionary<string, DateTimeOffset> _broken = new(StringComparer.Ordinal);
    private (string? Current, string? Next)? _followed;
    private string? _prefetched;
    private string? _completed;

    // Counts the changes of the network and the setting: what was begun before one tells nothing after it.
    private int _turn;

    /// <summary>
    /// Creates the helper of the player.
    /// </summary>
    /// <param name="access">
    /// Whether streams are allowed now.
    /// </param>
    /// <param name="streams">
    /// The addresses.
    /// </param>
    /// <param name="cache">
    /// What was received.
    /// </param>
    /// <param name="prefetcher">
    /// Receives the beginning of the next track.
    /// </param>
    /// <param name="tracks">
    /// Counts the failures.
    /// </param>
    /// <param name="clock">
    /// The clock.
    /// </param>
    /// <param name="logger">
    /// The log.
    /// </param>
    /// <param name="timeline">
    /// Measures the starts, or <see langword="null"/>.
    /// </param>
    /// <param name="loudness">
    /// Measures the loudness of the playing and the next track, or <see langword="null"/>.
    /// </param>
    public NetworkPlayback(INetworkTrackAccess access, NetworkStreamResolver streams, INetworkTrackCache cache, INetworkPrefetcher prefetcher, NetworkTrackStore tracks, TimeProvider clock,
        ILogger<NetworkPlayback> logger, NetworkStartTimeline? timeline = null, NetworkLoudness? loudness = null)
    {
        (_access, _streams, _cache, _prefetcher, _tracks, _clock, _logger, _timeline, _loudness) =
            (access, streams, cache, prefetcher, tracks, clock, logger, timeline, loudness);
        access.Changed += OnAccess;
    }

    /// <inheritdoc />
    public event Action? Changed;

    /// <inheritdoc />
    public event Action<string>? Unavailable;

    /// <inheritdoc />
    public NetworkTrackRefusal Refusal => _access.Refusal;

    /// <summary>
    /// The address of the next track that is being found, for the tests.
    /// </summary>
    internal Task Pending { get; private set; } = Task.CompletedTask;

    /// <summary>
    /// The address asked for ahead of a press, for the tests.
    /// </summary>
    internal Task Intended { get; private set; } = Task.CompletedTask;

    /// <inheritdoc />
    public bool IsWhole(string id) => _cache.IsWhole(id);

    /// <inheritdoc />
    public bool CanPlay(string id)
    {
        // A stream that is here whole needs no network, only the permission of the owner.
        if (_access.Refusal is var refusal and not NetworkTrackRefusal.None)
        {
            return refusal == NetworkTrackRefusal.NoNetwork && _cache.IsWhole(id);
        }

        lock (_lock)
        {
            if (_broken.TryGetValue(id, out var at))
            {
                if (_clock.GetUtcNow() - at < Rest)
                {
                    return false;
                }

                _broken.Remove(id);
            }
        }

        return true;
    }

    /// <inheritdoc />
    public void Follow(string? current, string? next)
    {
        string? before;
        int turn;
        lock (_lock)
        {
            if (_followed == (current, next))
            {
                return;
            }

            (before, turn) = (_followed?.Next, _turn);
            _followed = (current, next);
        }

        _streams.Current = current;
        _cache.Hold(current, next);
        _loudness?.Watch(current, next);
        if (next is not null && next != before && !_cache.IsWhole(next) && _access.Refusal == NetworkTrackRefusal.None)
        {
            Pending = PrepareAsync(next, turn);
        }
    }

    /// <inheritdoc />
    public void Prefetch(string id, long? durationMs, long milliseconds)
    {
        lock (_lock)
        {
            if (_prefetched == id)
            {
                return;
            }
        }

        if (_access.Refusal != NetworkTrackRefusal.None || _cache.IsWhole(id))
        {
            return;
        }

        lock (_lock)
        {
            _prefetched = id;
        }

        _prefetcher.Start(id, _cache.Length(id) is { } length && durationMs is > 0 and var duration
            ? Math.Min(length, length * milliseconds / duration + 1) : BytesPerSecond * milliseconds / 1000);
    }

    /// <inheritdoc />
    public void Complete(string id)
    {
        if (_completed == id || _access.Refusal != NetworkTrackRefusal.None || _cache.Length(id) is not { } length)
        {
            return;
        }

        _completed = id;
        if (_cache.Missing(id) is > 0 and var missing && missing <= length / 10)
        {
            _prefetcher.Start(id, length);
        }
    }

    /// <inheritdoc />
    public long BufferedMs(string id, long? durationMs) => _cache.IsWhole(id) ? long.MaxValue
        : _cache.Length(id) is > 0 and var length && durationMs is > 0 and var duration ? _cache.CachedBytes(id) * duration / length
        : _cache.CachedBytes(id) * 1000 / BytesPerSecond;

    /// <inheritdoc />
    public void Starting(string id, TimeSpan waited) => _timeline?.Press(id, waited);

    /// <inheritdoc />
    public void Abandoned(string id) => _timeline?.Abandon(id);

    /// <inheritdoc />
    public void Sounding(string id) => _timeline?.Mark(id, NetworkStartStage.Sound);

    /// <inheritdoc />
    public void Intend(string id)
    {
        // A track that is here whole needs no address; one that broke a moment ago is left alone.
        if (!CanPlay(id) || _cache.IsWhole(id))
        {
            return;
        }

        Intended = _streams.PrepareAsync(id, interactive: true);
    }

    /// <inheritdoc />
    public void Failed(string id)
    {
        _timeline?.Fail(id);
        lock (_lock)
        {
            Break(id);
        }

        // Without a network the track is not to blame.
        if (_access.Refusal == NetworkTrackRefusal.None)
        {
            _ = CountAsync(id);
        }
    }

    /// <inheritdoc />
    public void Dispose() => _access.Changed -= OnAccess;

    private async Task PrepareAsync(string id, int turn)
    {
        // An address that only took too long says nothing about the track: it is asked for again in its turn, with the patience of the player.
        if (await _streams.PrepareAsync(id).ConfigureAwait(false) is not false)
        {
            return;
        }

        // Without a network the track is not to blame, and what failed before it came back says nothing about now.
        var refused = _access.Refusal != NetworkTrackRefusal.None;
        lock (_lock)
        {
            if (refused || turn != _turn)
            {
                return;
            }

            Break(id);
        }

        _ = CountAsync(id);
        Unavailable?.Invoke(id);
    }

    private void Break(string id)
    {
        _broken[id] = _clock.GetUtcNow();
        _prefetched = _prefetched == id ? null : _prefetched;
    }

    private async Task CountAsync(string id)
    {
        try
        {
            await _tracks.FailedAsync(id).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            _logger.LogWarning(exception, "The failure of a stream could not be written down.");
        }
    }

    private void OnAccess()
    {
        var allowed = _access.Refusal == NetworkTrackRefusal.None;
        lock (_lock)
        {
            _turn++;
            if (allowed)
            {
                // The next track was not prepared while there was no network.
                _broken.Clear();
                _followed = null;
                _prefetched = null;
            }
        }

        if (!allowed)
        {
            _prefetcher.Stop();
        }

        Changed?.Invoke();
    }
}
