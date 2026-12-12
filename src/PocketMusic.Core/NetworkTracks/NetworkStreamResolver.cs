using System.Globalization;
using Microsoft.Extensions.Logging;
using PocketMusic.Core.Acquisition;
using PocketMusic.Core.Metadata.Outbound;
using PocketMusic.Core.Playback;
using PocketMusic.Core.Search.Online;

namespace PocketMusic.Core.NetworkTracks;

/// <summary>
/// Finds the stream of one copy for the radio and the mixes.
/// </summary>
public interface INetworkStreamSource
{
    /// <summary>
    /// Finds the address of the stream and checks that it answers.
    /// </summary>
    /// <param name="copy">
    /// The copy.
    /// </param>
    /// <param name="intent">
    /// The operation the requests belong to.
    /// </param>
    /// <param name="selector">
    /// The formats in the order of preference.
    /// </param>
    /// <param name="token">
    /// Stops the search.
    /// </param>
    /// <returns>
    /// The stream.
    /// </returns>
    Task<PreviewItem> ResolveAsync(NormalizedCopy copy, OutboundIntent intent, string selector, CancellationToken token);
}

/// <summary>
/// The stream of a network track as it can be opened now.
/// </summary>
/// <param name="Id">
/// The stable ID.
/// </param>
/// <param name="Url">
/// The address. It is never stored.
/// </param>
/// <param name="Headers">
/// The headers the address needs.
/// </param>
/// <param name="ExpiresAt">
/// Until when the address answers.
/// </param>
public sealed record NetworkStream(string Id, string Url, IReadOnlyDictionary<string, string> Headers, DateTimeOffset ExpiresAt);

/// <summary>
/// The stream of a network track cannot be had now.
/// </summary>
public sealed class NetworkStreamException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>
/// Keeps the addresses of the streams in memory for as long as they answer: the address of a track is asked for when the track becomes the
/// next one, again when it has expired, and once more when the server refuses it. A request under way ends as soon as streams are not allowed.
/// </summary>
public sealed class NetworkStreamResolver : IDisposable
{
    /// <summary>
    /// How long the player waits for an address it needs at once.
    /// </summary>
    public static readonly TimeSpan Patience = TimeSpan.FromSeconds(10);

    // While another track plays there is time.
    private static readonly TimeSpan Ahead = TimeSpan.FromSeconds(40);

    // An address that ends in the middle of a track is of no use.
    private static readonly TimeSpan Margin = TimeSpan.FromMinutes(5);

    // An address that does not tell when it ends.
    private static readonly TimeSpan UnknownLife = TimeSpan.FromHours(1);

    // So long one line of «Что приложение отправляло» stands for a track.
    private static readonly TimeSpan Run = TimeSpan.FromHours(6);

    private readonly INetworkStreamSource _source;
    private readonly NetworkTrackStore _tracks;
    private readonly INetworkTrackAccess _access;
    private readonly INetworkTrackCache _cache;
    private readonly TimeProvider _clock;
    private readonly ILogger<NetworkStreamResolver> _logger;
    private readonly Func<bool> _wifiOnly;
    private readonly Lock _lock = new();
    private readonly Dictionary<string, NetworkStream> _streams = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Task<NetworkStream>> _asking = new(StringComparer.Ordinal);
    private readonly Dictionary<string, (Guid Id, DateTimeOffset At)> _runs = new(StringComparer.Ordinal);
    private readonly ITimer _ending;

    // Ends every request when the setting, the source or the network does not allow streams any more.
    private CancellationTokenSource _allowed = new();

    /// <summary>
    /// Creates the resolver.
    /// </summary>
    /// <param name="source">
    /// Asks YouTube for an address.
    /// </param>
    /// <param name="tracks">
    /// The copies of the tracks.
    /// </param>
    /// <param name="access">
    /// Whether streams are allowed now.
    /// </param>
    /// <param name="cache">
    /// What was received already: the address has to lead to the same format.
    /// </param>
    /// <param name="wifiOnly">
    /// Whether «Новое из сети» is «Только Wi-Fi».
    /// </param>
    /// <param name="clock">
    /// The clock.
    /// </param>
    /// <param name="logger">
    /// The log.
    /// </param>
    public NetworkStreamResolver(INetworkStreamSource source, NetworkTrackStore tracks, INetworkTrackAccess access, INetworkTrackCache cache, Func<bool> wifiOnly, TimeProvider clock,
        ILogger<NetworkStreamResolver> logger)
    {
        (_source, _tracks, _access, _cache, _wifiOnly, _clock, _logger) = (source, tracks, access, cache, wifiOnly, clock, logger);
        _ending = clock.CreateTimer(_ => Forget(), null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        access.Changed += OnAccess;
    }

    /// <summary>
    /// The track that sounds: what was received of it is never thrown away for another format.
    /// </summary>
    internal string? Current { get; set; }

    /// <summary>
    /// How many addresses are in memory, for the tests.
    /// </summary>
    internal int Known
    {
        get
        {
            lock (_lock)
            {
                return _streams.Count;
            }
        }
    }

    /// <summary>
    /// Gets an address that answers, the known one or a new one.
    /// </summary>
    /// <param name="id">
    /// The stable ID.
    /// </param>
    /// <param name="patience">
    /// How long the player can still wait; ten seconds when it has just begun to.
    /// </param>
    /// <param name="token">
    /// Gives up waiting.
    /// </param>
    /// <returns>
    /// The stream.
    /// </returns>
    /// <exception cref="NetworkStreamException">
    /// Streams are not allowed now, the source did not answer in time, or it has no stream.
    /// </exception>
    public Task<NetworkStream> GetAsync(string id, TimeSpan? patience = null, CancellationToken token = default) => WaitAsync(Find(id, refused: null), patience, token);

    /// <summary>
    /// Gets another address after the server refused one.
    /// </summary>
    /// <param name="id">
    /// The stable ID.
    /// </param>
    /// <param name="refused">
    /// The address that was refused.
    /// </param>
    /// <param name="patience">
    /// How long the player can still wait.
    /// </param>
    /// <param name="token">
    /// Gives up waiting.
    /// </param>
    /// <returns>
    /// The stream.
    /// </returns>
    public Task<NetworkStream> RenewAsync(string id, string refused, TimeSpan? patience = null, CancellationToken token = default) => WaitAsync(Find(id, refused), patience, token);

    /// <summary>
    /// Finds the address of the next track while the one before it plays.
    /// </summary>
    /// <param name="id">
    /// The stable ID.
    /// </param>
    /// <returns>
    /// Whether the address is here.
    /// </returns>
    public async Task<bool> PrepareAsync(string id)
    {
        try
        {
            await Find(id, refused: null).ConfigureAwait(false);
            return true;
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            _logger.LogInformation("The stream of the next track could not be prepared ({ErrorType}).", (exception.InnerException ?? exception).GetType().Name);
            return false;
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        _access.Changed -= OnAccess;
        _ending.Dispose();
        _allowed.Cancel();
    }

    private void OnAccess()
    {
        if (_access.Refusal == NetworkTrackRefusal.None)
        {
            return;
        }

        CancellationTokenSource ended;
        lock (_lock)
        {
            ended = _allowed;
            _allowed = new CancellationTokenSource();
            _asking.Clear();
        }

        // The extractor stops with its request.
        ended.Cancel();
    }

    // An address is not kept longer than it answers, also when nobody asks for the track again.
    private void Forget()
    {
        lock (_lock)
        {
            var now = _clock.GetUtcNow();
            foreach (var ended in _streams.Where(s => s.Value.ExpiresAt <= now).Select(s => s.Key).ToArray())
            {
                _streams.Remove(ended);
            }

            if (_streams.Count > 0)
            {
                _ending.Change(_streams.Values.Min(s => s.ExpiresAt) - now, Timeout.InfiniteTimeSpan);
            }
        }
    }

    // Everything that waits for a track waits for one request.
    private Task<NetworkStream> Find(string id, string? refused)
    {
        lock (_lock)
        {
            if (_asking.TryGetValue(id, out var running))
            {
                return running;
            }

            if (_streams.TryGetValue(id, out var known) && known.Url != refused && known.ExpiresAt - Margin > _clock.GetUtcNow())
            {
                return Task.FromResult(known);
            }

            _streams.Remove(id);
            if (_access.Refusal != NetworkTrackRefusal.None)
            {
                return Task.FromException<NetworkStream>(new NetworkStreamException("Streams are not allowed now."));
            }

            var allowed = _allowed.Token;
            var task = Task.Run(() => AskAsync(id, allowed));
            _asking[id] = task;
            _ = task.ContinueWith(_ =>
            {
                lock (_lock)
                {
                    // A request that was ended has left its place to a later one.
                    if (_asking.GetValueOrDefault(id) == task)
                    {
                        _asking.Remove(id);
                    }
                }
            }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            return task;
        }
    }

    private async Task<NetworkStream> AskAsync(string id, CancellationToken allowed)
    {
        using var late = new CancellationTokenSource(Ahead, _clock);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(late.Token, allowed);
        try
        {
            if (await _tracks.FindAsync(id, stop.Token).ConfigureAwait(false) is not var (track, known))
            {
                throw new NetworkStreamException("The track is not known any more.");
            }

            var received = _cache.CachedBytes(id) > 0;
            var selector = known is not null && received ? known + "/" + AudioProfile.Selector : AudioProfile.Selector;
            var item = await _source.ResolveAsync(NetworkTrackTable.CopyOf(track), Intent(id), selector, stop.Token).WaitAsync(stop.Token).ConfigureAwait(false);
            var format = Query(item.StreamUrl, "itag");
            if (received && format != known)
            {
                // Bytes of two formats make no file.
                if (id == Current)
                {
                    throw new NetworkStreamException("The stream has another format now.");
                }

                _cache.Remove(id);
            }

            if (format != known)
            {
                await _tracks.SetFormatAsync(id, format, stop.Token).ConfigureAwait(false);
            }

            var expires = long.TryParse(Query(item.StreamUrl, "expire"), NumberStyles.None, CultureInfo.InvariantCulture, out var seconds)
                ? DateTimeOffset.FromUnixTimeSeconds(seconds) : _clock.GetUtcNow() + UnknownLife;
            if (expires <= _clock.GetUtcNow())
            {
                throw new NetworkStreamException("The address has ended already.");
            }

            var stream = new NetworkStream(id, item.StreamUrl, item.Headers, expires);
            lock (_lock)
            {
                stop.Token.ThrowIfCancellationRequested();
                _streams[id] = stream;
            }

            Forget();

            return stream;
        }
        catch (Exception exception) when (exception is not (OutOfMemoryException or NetworkStreamException))
        {
            throw new NetworkStreamException("The source gave no stream.", exception);
        }
    }

    private async Task<NetworkStream> WaitAsync(Task<NetworkStream> found, TimeSpan? patience, CancellationToken token)
    {
        try
        {
            return await found.WaitAsync(patience ?? Patience, _clock, token).ConfigureAwait(false);
        }
        catch (TimeoutException exception)
        {
            throw new NetworkStreamException("The source did not answer in time.", exception);
        }
    }

    private OutboundIntent Intent(string id)
    {
        var now = _clock.GetUtcNow();
        lock (_lock)
        {
            foreach (var old in _runs.Where(r => now - r.Value.At > Run).Select(r => r.Key).ToArray())
            {
                _runs.Remove(old);
            }

            if (!_runs.TryGetValue(id, out var run))
            {
                _runs[id] = run = (Guid.NewGuid(), now);
            }

            return OutboundIntent.NetworkTrack(id, _wifiOnly(), run.Id);
        }
    }

    private static string? Query(string address, string name)
    {
        foreach (var part in new Uri(address).Query.TrimStart('?').Split('&'))
        {
            if (part.StartsWith(name + "=", StringComparison.Ordinal))
            {
                return part[(name.Length + 1)..];
            }
        }

        return null;
    }
}

/// <summary>
/// Checks every request the player itself sends for the stream of a network track, on its loader thread: the setting and the network may have
/// changed since the address was found.
/// </summary>
/// <param name="access">
/// Whether streams are allowed now.
/// </param>
public sealed class NetworkStreamGuard(INetworkTrackAccess access)
{
    /// <summary>
    /// Whether a request may leave.
    /// </summary>
    /// <param name="address">
    /// The address of the request or of a redirect.
    /// </param>
    /// <returns>
    /// <see langword="true"/> for a media server of YouTube while streams are allowed.
    /// </returns>
    public bool Allows(string? address) => access.Refusal == NetworkTrackRefusal.None && address is not null && PreviewStreamPolicy.IsAllowed(address) &&
        Preview.PreviewStreamGuard.ProviderOf(address) == OutboundProvider.YouTubeMusic;
}
