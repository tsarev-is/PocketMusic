using Android.Content;
using Com.Pocketmusic.Playback;
using Microsoft.Extensions.Logging;
using PocketMusic.Core.NetworkTracks;
using PocketMusic.Core.Settings;

namespace PocketMusic.Android.Playback;

/// <summary>
/// The received streams of the tracks outside the collection, in <c>CacheDir/network-tracks</c>: the cache of Media3 keeps the bytes, the policy
/// of the app decides what leaves. It is opened by the first question, away from the start of the app.
/// </summary>
internal sealed class NetworkTrackCache : Java.Lang.Object, NetworkSources.IRoom, PlaybackSources.INetworkProvider, INetworkTrackCache, INetworkPrefetcher, INetworkStockFiller
{
    internal const string Folder = "network-tracks";

    private static readonly TimeSpan CancelAgain = TimeSpan.FromMilliseconds(200);

    private readonly Lazy<NetworkSources> _sources;
    private readonly NetworkCachePolicy _policy;
    private readonly ILogger<NetworkTrackCache> _logger;

    /// <summary>
    /// Prepares the cache without opening it.
    /// </summary>
    /// <param name="context">
    /// The app.
    /// </param>
    /// <param name="settings">
    /// Keeps «Запас новой музыки».
    /// </param>
    /// <param name="clock">
    /// The time of the uses.
    /// </param>
    /// <param name="logger">
    /// The log.
    /// </param>
    /// <param name="streams">
    /// Finds the addresses; it asks this cache, so it is made later.
    /// </param>
    public NetworkTrackCache(Context context, ISettingsStore settings, TimeProvider clock, ILogger<NetworkTrackCache> logger, Func<NetworkSources.IStreams> streams)
    {
        _logger = logger;
        _policy = new NetworkCachePolicy(settings.Get(NetworkTrackSettings.CacheLimit) * 1024L * 1024, clock);
        _sources = new(() => new NetworkSources(context, Path.Combine(context.CacheDir!.AbsolutePath, Folder), this, streams()));
    }

    private NetworkSources Sources => _sources.Value;

    /// <inheritdoc />
    public NetworkSources? Network() => Sources;

    /// <inheritdoc />
    public long CachedBytes(string id) => Try(sources => sources.Cached(id), 0);

    /// <inheritdoc />
    public long? Length(string id) => Try(sources => sources.Length(id), -1) is >= 0 and var length ? length : null;

    /// <inheritdoc />
    public long? Missing(string id) => Try(sources => sources.Missing(id), -1) is >= 0 and var missing ? missing : null;

    /// <inheritdoc />
    public bool IsWhole(string id) => Missing(id) == 0 && Length(id) > 0;

    /// <inheritdoc />
    public Task<bool> CopyAsync(string id, string path, CancellationToken token) => Task.Run(() =>
    {
        if (!IsWhole(id))
        {
            return false;
        }

        try
        {
            Sources.Copy(id, path);
            token.ThrowIfCancellationRequested();
            return new FileInfo(path).Length == Length(id);
        }
        catch (Java.Lang.Throwable exception)
        {
            token.ThrowIfCancellationRequested();
            _logger.LogInformation("A cached stream could not be copied ({ErrorType}).", exception.GetType().Name);
            return false;
        }
    }, token);

    /// <inheritdoc />
    public void Remove(string id) => Try(sources =>
    {
        sources.Remove(id);
        return 0L;
    }, 0);

    /// <inheritdoc />
    public IReadOnlySet<string> Whole()
    {
        try
        {
            return (Sources.Whole() ?? []).ToHashSet(StringComparer.Ordinal);
        }
        catch (Java.Lang.Throwable exception)
        {
            _logger.LogWarning("The cache of the streams could not be read ({ErrorType}).", exception.GetType().Name);
            return new HashSet<string>();
        }
    }

    /// <inheritdoc />
    public void Keep(IReadOnlyCollection<string> ids) => _policy.Keep(ids);

    /// <inheritdoc />
    public async Task<bool> FillAsync(string id, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        // A thread of its own: the system gives a background thread a small part of the processor, and a thread of the pool would keep the priority.
        var thread = new Thread(() =>
        {
            try
            {
                global::Android.OS.Process.SetThreadPriority(global::Android.OS.ThreadPriority.Background);
                Sources.Stock(id);
            }
            catch (Java.Lang.Throwable exception)
            {
                var answer = exception as AndroidX.Media3.DataSource.HttpDataSourceInvalidResponseCodeException ?? exception.Cause as AndroidX.Media3.DataSource.HttpDataSourceInvalidResponseCodeException;
                _logger.LogInformation("A stream could not be received ahead ({ErrorType}, answer {Code}, {Cause}, {Bytes} bytes are here).", exception.GetType().Name,
                    answer?.ResponseCode ?? 0, exception.Cause?.GetType().Name, CachedBytes(id));
            }
            finally
            {
                done.SetResult();
            }
        }) { IsBackground = true, Name = "NetworkStock" };
        thread.Start();

        // Not on the thread that ends the work, which may be that of the screen. The receiving may be about to begin: it is told until it ends.
        await using var ending = token.Register(() => _ = Task.Run(async () =>
        {
            while (!done.Task.IsCompleted)
            {
                Try(sources =>
                {
                    sources.Cancel(id);
                    return 0L;
                }, 0);
                await Task.Delay(CancelAgain).ConfigureAwait(false);
            }
        })).ConfigureAwait(false);
        await done.Task.ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        return IsWhole(id);
    }

    /// <inheritdoc />
    public void Hold(string? current, string? next) => _policy.Hold(current, next);

    /// <inheritdoc />
    public long Size() => Try(sources => sources.Size(), 0);

    /// <inheritdoc />
    public long Clear()
    {
        var before = Size();
        RemoveAll(_policy.Clear());
        return Math.Max(0, before - Size());
    }

    /// <inheritdoc />
    public void SetLimit(long bytes)
    {
        // The files of the last run are counted once the cache is open.
        Size();
        RemoveAll(_policy.SetLimit(bytes));
    }

    /// <inheritdoc />
    public void Start(string id, long bytes) => _ = Task.Run(() =>
    {
        try
        {
            Sources.Fill(id, bytes);
        }
        catch (Java.Lang.Throwable exception)
        {
            // The player asks for the same bytes itself when the track comes.
            _logger.LogInformation("The beginning of a stream could not be received ({ErrorType}).", exception.GetType().Name);
        }
    });

    /// <inheritdoc />
    public void Stop()
    {
        // Nothing was received yet when the cache was never opened. Closing a connection may not run on the main thread.
        if (_sources.IsValueCreated)
        {
            _ = Task.Run(() => Try(sources =>
            {
                sources.Stop();
                return 0L;
            }, 0));
        }
    }

    void NetworkSources.IRoom.Added(string? id, long bytes, long usedAt) => _policy.Added(id!, bytes, usedAt);

    void NetworkSources.IRoom.Removed(string? id, long bytes) => _policy.Removed(id!, bytes);

    string[]? NetworkSources.IRoom.MakeRoom(long bytes) => [.. _policy.MakeRoom(bytes)];

    private void RemoveAll(IEnumerable<string> ids)
    {
        foreach (var id in ids)
        {
            Remove(id);
        }
    }

    // A cache that cannot be opened (a full disk) is an empty one: the tracks play from the network.
    private long Try(Func<NetworkSources, long> read, long without)
    {
        try
        {
            return read(Sources);
        }
        catch (Java.Lang.Throwable exception)
        {
            _logger.LogWarning("The cache of the streams could not be read ({ErrorType}).", exception.GetType().Name);
            return without;
        }
    }
}

/// <summary>
/// Gives the loader threads of the player the addresses of the streams, and lets only requests to the hosts of the source leave.
/// </summary>
/// <param name="resolver">
/// Finds the addresses.
/// </param>
/// <param name="guard">
/// Knows the hosts, the setting and the network.
/// </param>
/// <param name="access">
/// Whether streams are allowed now.
/// </param>
/// <param name="clock">
/// Measures the silence of a stream.
/// </param>
/// <param name="timeline">
/// Measures the start of a track, or <see langword="null"/>.
/// </param>
internal sealed class NetworkTrackStreams(NetworkStreamResolver resolver, NetworkStreamGuard guard, INetworkTrackAccess access, TimeProvider clock,
    NetworkStartTimeline? timeline = null) : Java.Lang.Object, NetworkSources.IStreams
{
    /// <inheritdoc />
    public bool Allows(string? url, bool redirect) => guard.Allows(url);

    /// <inheritdoc />
    public bool Allowed() => access.Refusal == NetworkTrackRefusal.None;

    /// <inheritdoc />
    public IStreamStall Stall() => new Patience(new NetworkStreamStall(clock));

    /// <inheritdoc />
    public void Received(string? id)
    {
        if (!string.IsNullOrEmpty(id))
            timeline?.Mark(id, NetworkStartStage.Bytes);
    }

    /// <inheritdoc />
    public string[]? Find(string? id, string? refused, long patienceMs)
    {
        var patience = TimeSpan.FromMilliseconds(Math.Max(1, patienceMs));
        try
        {
            var stream = (refused is null ? resolver.GetAsync(id!, patience) : resolver.RenewAsync(id!, refused, patience)).GetAwaiter().GetResult();
            return [stream.Url, .. stream.Headers.SelectMany(header => new[] { header.Key, header.Value })];
        }
        catch (NetworkStreamException)
        {
            return null;
        }
    }

    private sealed class Patience(NetworkStreamStall stall) : Java.Lang.Object, IStreamStall
    {
        public long Stalled(long alreadyMs) => (long)stall.Stalled(TimeSpan.FromMilliseconds(alreadyMs)).TotalMilliseconds;

        public bool Renew() => stall.Renew();

        public void GoesOn() => stall.GoesOn();
    }
}
