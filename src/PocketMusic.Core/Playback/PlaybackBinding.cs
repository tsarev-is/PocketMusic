using Microsoft.Extensions.Logging;
using PocketMusic.Core.InternetRadio;
using PocketMusic.Core.Settings;

namespace PocketMusic.Core.Playback;

/// <summary>
/// Binds the queue of a host to the rest of the app: what changes elsewhere, on any thread, reaches the queue on the thread of the player.
/// </summary>
public sealed class PlaybackBinding : IDisposable
{
    private readonly PlaybackCoordinator _engine;
    private readonly RadioStations _stations;
    private readonly StreamingConsents _consents;
    private readonly Action<Action> _post;
    private readonly ILogger _log;
    private readonly Lock _gate = new();
    private (int Turn, IReadOnlyList<RadioStation> Stations) _favorites = (0, []);
    private int _favoritesTurn;
    private volatile bool _disposed;

    /// <summary>
    /// Follows the app until it is disposed.
    /// </summary>
    /// <param name="engine">
    /// The queue.
    /// </param>
    /// <param name="stations">
    /// The stations.
    /// </param>
    /// <param name="consents">
    /// The permissions of the streams.
    /// </param>
    /// <param name="post">
    /// Runs an action later on the thread of the player.
    /// </param>
    /// <param name="log">
    /// The log of the host.
    /// </param>
    public PlaybackBinding(PlaybackCoordinator engine, RadioStations stations, StreamingConsents consents, Action<Action> post, ILogger log)
    {
        (_engine, _stations, _consents, _post, _log) = (engine, stations, consents, post, log);
        _stations.Changed += OnStations;
        Station = ReadStationAsync(ReadFavoritesAsync(() => _stations.FavoritesAsync()));
    }

    /// <summary>
    /// The station the player held when the app ended, read once after the favourite ones.
    /// </summary>
    public Task<RadioStation?> Station { get; }

    /// <summary>
    /// The favourite stations of the last read, on any thread.
    /// </summary>
    public IReadOnlyList<RadioStation> Favorites
    {
        get
        {
            lock (_gate)
                return _favorites.Stations;
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        _disposed = true;
        _stations.Changed -= OnStations;
    }

    // Reads overlap, and one that began earlier may end later: it knows less than what is here already.
    internal async Task ReadFavoritesAsync(Func<Task<IReadOnlyList<RadioStation>>> read)
    {
        var turn = Interlocked.Increment(ref _favoritesTurn);
        try
        {
            var stations = await read().ConfigureAwait(false);
            lock (_gate)
            {
                if (turn < _favorites.Turn)
                    return;
                _favorites = (turn, stations);
            }

            Post(() => _engine.SetRadioFavorites(Favorites));
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            _log.LogWarning($"Could not read the favourite stations ({exception.GetType().Name}).");
        }
    }

    private async Task<RadioStation?> ReadStationAsync(Task favorites)
    {
        try
        {
            await _consents.InternetRadio.Ready.ConfigureAwait(false);
            if (!_consents.InternetRadio.Enabled)
                return null;
            await favorites.ConfigureAwait(false);
            return await _stations.SessionAsync().ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            _log.LogWarning($"Could not read the station of the player ({exception.GetType().Name}).");
            return null;
        }
    }

    private void OnStations() => _ = ReadFavoritesAsync(() => _stations.FavoritesAsync());

    private void Post(Action action)
    {
        if (!_disposed)
            _post(() =>
            {
                if (!_disposed)
                    action();
            });
    }
}
