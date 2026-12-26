using Microsoft.Extensions.Logging;
using PocketMusic.Core.Acquisition;
using PocketMusic.Core.InternetRadio;
using PocketMusic.Core.Library;
using PocketMusic.Core.Library.Favorites;
using PocketMusic.Core.NetworkTracks;
using PocketMusic.Core.Platform;
using PocketMusic.Core.Podcasts;
using PocketMusic.Core.Recommendations.Control;
using PocketMusic.Core.Settings;

namespace PocketMusic.Core.Playback;

/// <summary>
/// Binds the queue of a host to the rest of the app: what changes elsewhere, on any thread, reaches the queue on the thread of the player,
/// in the order it was told. It also knows whether the saved queue is back.
/// </summary>
public sealed class PlaybackBinding : IDisposable
{
    private readonly PlaybackCoordinator _engine;
    private readonly SoftFader _fader;
    private readonly ISettingsStore _settings;
    private readonly LibraryEvents _library;
    private readonly IStorageAccess _access;
    private readonly INetworkStatus _network;
    private readonly INetworkPlayback _networkTracks;
    private readonly DownloadJobStore _downloads;
    private readonly PodcastStore _podcasts;
    private readonly PodcastDownloads _episodes;
    private readonly RadioStations _stations;
    private readonly StreamingConsents _consents;
    private readonly IFavoritesService _favorites;
    private readonly TasteReactions _reactions;
    private readonly Action<Action> _post;
    private readonly ILogger _log;
    private readonly Action? _filesChanged;
    private readonly CancellationTokenSource _lifetime = new();
    private readonly CancellationToken _ended;
    private readonly Reads _stationReads = new();
    private readonly Reads _episodeReads = new();
    private bool _readable;
    private volatile bool _disposed;

    // Counts the reads of one list.
    private sealed class Reads
    {
        public int Begun;
    }

    /// <summary>
    /// Tells the queue how things are now, and follows them until it is disposed.
    /// </summary>
    /// <param name="engine">
    /// The queue.
    /// </param>
    /// <param name="fader">
    /// The soft fades of its commands.
    /// </param>
    /// <param name="settings">
    /// The settings.
    /// </param>
    /// <param name="library">
    /// The changes of the library.
    /// </param>
    /// <param name="access">
    /// The folder with the music.
    /// </param>
    /// <param name="network">
    /// The state of the network.
    /// </param>
    /// <param name="networkTracks">
    /// The tracks outside the collection.
    /// </param>
    /// <param name="downloads">
    /// Tells when such a track has come into the collection.
    /// </param>
    /// <param name="podcasts">
    /// The podcasts.
    /// </param>
    /// <param name="episodes">
    /// The downloaded episodes.
    /// </param>
    /// <param name="stations">
    /// The stations.
    /// </param>
    /// <param name="consents">
    /// The permissions of the streams.
    /// </param>
    /// <param name="favorites">
    /// The favourites: a ♥ takes «Меньше такого» back.
    /// </param>
    /// <param name="reactions">
    /// The answers about tracks.
    /// </param>
    /// <param name="post">
    /// Runs an action later on the thread of the player.
    /// </param>
    /// <param name="log">
    /// The log of the host.
    /// </param>
    /// <param name="filesChanged">
    /// Runs on the thread of the player before the queue looks at changed files.
    /// </param>
    public PlaybackBinding(PlaybackCoordinator engine, SoftFader fader, ISettingsStore settings, LibraryEvents library, IStorageAccess access,
        INetworkStatus network, INetworkPlayback networkTracks, DownloadJobStore downloads, PodcastStore podcasts, PodcastDownloads episodes,
        RadioStations stations, StreamingConsents consents, IFavoritesService favorites, TasteReactions reactions, Action<Action> post, ILogger log,
        Action? filesChanged = null)
    {
        (_engine, _fader, _settings, _library, _access, _network) = (engine, fader, settings, library, access, network);
        (_networkTracks, _downloads, _podcasts, _episodes, _stations) = (networkTracks, downloads, podcasts, episodes, stations);
        (_consents, _favorites, _reactions, _post, _log, _filesChanged) = (consents, favorites, reactions, post, log, filesChanged);
        _ended = _lifetime.Token;
        _readable = IsReadable;
        TellNetwork();
        TellFades();

        _settings.Changed += OnSetting;
        _library.Changed += OnLibrary;
        _library.AnalysisChanged += OnAnalysis;
        _library.SoundChanged += OnMeasured;
        _access.Changed += OnAccess;
        _network.Changed += OnNetwork;
        _networkTracks.Changed += OnNetworkTracks;
        _networkTracks.Unavailable += OnNetworkTrackUnavailable;
        _downloads.NetworkTrackAdopted += OnNetworkTrackAdopted;
        _podcasts.Removed += OnPodcastRemoved;
        _podcasts.ProgressTaken += OnProgressTaken;
        _episodes.Changed += OnEpisodes;
        _stations.Changed += OnStations;
        _consents.Podcasts.Changed += OnPodcastConsent;
        _consents.VideoPodcasts.Changed += OnVideoConsent;
        _consents.InternetRadio.Changed += OnRadioConsent;
        _favorites.Changed += OnFavorites;
        _reactions.Changed += OnReactions;
        Station = ReadStationAsync(ReadStationsAsync(() => _stations.FavoritesAsync(_ended)));
    }

    /// <summary>
    /// Whether the saved queue is back. Until then the changes of the library are not news to the queue.
    /// </summary>
    public bool IsRestored { get; private set; }

    /// <summary>
    /// The station the player held when the app ended, read once after the favourite ones.
    /// </summary>
    public Task<RadioStation?> Station { get; }

    private bool IsReadable => _access is { HasCollectionAccess: true, IsMounted: true };

    /// <inheritdoc />
    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        _lifetime.Cancel();
        _lifetime.Dispose();
        _settings.Changed -= OnSetting;
        _library.Changed -= OnLibrary;
        _library.AnalysisChanged -= OnAnalysis;
        _library.SoundChanged -= OnMeasured;
        _access.Changed -= OnAccess;
        _network.Changed -= OnNetwork;
        _networkTracks.Changed -= OnNetworkTracks;
        _networkTracks.Unavailable -= OnNetworkTrackUnavailable;
        _downloads.NetworkTrackAdopted -= OnNetworkTrackAdopted;
        _podcasts.Removed -= OnPodcastRemoved;
        _podcasts.ProgressTaken -= OnProgressTaken;
        _episodes.Changed -= OnEpisodes;
        _stations.Changed -= OnStations;
        _consents.Podcasts.Changed -= OnPodcastConsent;
        _consents.VideoPodcasts.Changed -= OnVideoConsent;
        _consents.InternetRadio.Changed -= OnRadioConsent;
        _favorites.Changed -= OnFavorites;
        _reactions.Changed -= OnReactions;
    }

    /// <summary>
    /// Puts back what the player held when the app ended, paused: no stream is opened by itself. Runs on the thread of the player.
    /// </summary>
    /// <param name="queue">
    /// The saved queue.
    /// </param>
    /// <param name="episode">
    /// The episode over it.
    /// </param>
    /// <param name="station">
    /// The station over it.
    /// </param>
    /// <param name="installWindow">
    /// Whether the player gets the tracks at once.
    /// </param>
    public void Restore(PlaybackSnapshot queue, Episode? episode, RadioStation? station, bool installWindow = true)
    {
        IsRestored = true;
        _engine.Restore(queue, installWindow);
        if (episode is not null && MayPlay(episode))
            _engine.StartEpisode(episode, restore: true);
        else if (station is not null && _consents.InternetRadio.Enabled)
            _engine.RestoreRadio(station);
    }

    /// <summary>
    /// Whether an episode may play: its file is here, or its stream is allowed.
    /// </summary>
    /// <param name="episode">
    /// The episode.
    /// </param>
    /// <returns>
    /// <see langword="true"/> when it may.
    /// </returns>
    public bool MayPlay(Episode episode) =>
        episode.Downloaded || (episode.Video is null ? _consents.Podcasts : _consents.VideoPodcasts).Enabled;

    /// <summary>
    /// Looks for the files again when the storage is back. Runs on the thread of the player, also with its ticks: not every host is told.
    /// </summary>
    public void CheckAccess()
    {
        var readable = IsReadable;
        if (readable && !_readable && IsRestored)
        {
            _filesChanged?.Invoke();
            _engine.RecheckFiles();
        }

        _readable = readable;
    }

    /// <summary>
    /// Takes the new measurements of tracks: the entries after the playing one get their gain.
    /// </summary>
    /// <param name="tracks">
    /// The tracks.
    /// </param>
    public void OnMeasured(IReadOnlyList<long> tracks) => Post(() =>
    {
        if (IsRestored)
            _ = RefreshMeasurementsAsync(tracks);
    });

    internal Task ReadStationsAsync(Func<Task<IReadOnlyList<RadioStation>>> read) =>
        ReadAsync(_stationReads, "the favourite stations", read, _engine.SetRadioFavorites);

    internal Task ReadEpisodesAsync(Func<Task<Dictionary<string, string>>> read) =>
        ReadAsync(_episodeReads, "the files of the episodes", read, _engine.DownloadsChanged);

    // Reads overlap, and one that began earlier may end later. Only the last one counts: a list that is being read again is out of date.
    private async Task ReadAsync<T>(Reads reads, string what, Func<Task<T>> read, Action<T> show)
    {
        var turn = Interlocked.Increment(ref reads.Begun);
        try
        {
            var value = await read().ConfigureAwait(false);
            Post(() =>
            {
                if (turn == Volatile.Read(ref reads.Begun))
                    show(value);
            });
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            if (!_disposed)
                _log.LogWarning($"Could not read {what} ({exception.GetType().Name}).");
        }
    }

    private async Task<RadioStation?> ReadStationAsync(Task favorites)
    {
        try
        {
            await _consents.InternetRadio.Ready.WaitAsync(_ended).ConfigureAwait(false);
            if (!_consents.InternetRadio.Enabled || await _stations.SessionAsync(_ended).ConfigureAwait(false) is not { } station)
                return null;
            await favorites.ConfigureAwait(false);
            return station;
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            if (!_disposed)
                _log.LogWarning($"Could not read the station of the player ({exception.GetType().Name}).");
            return null;
        }
    }

    private void OnStations() => _ = ReadStationsAsync(() => _stations.FavoritesAsync(_ended));

    private void OnEpisodes() => _ = ReadEpisodesAsync(_podcasts.DownloadPathsAsync);

    private void OnSetting(string key)
    {
        if (key == SettingsKeys.Crossfade.Name || key == SettingsKeys.Smooth.Name || key == SettingsKeys.SoftFades.Name)
            Post(TellFades);
    }

    private void TellFades()
    {
        _fader.Enabled = _settings.Get(SettingsKeys.SoftFades);
        if (!_fader.Enabled)
            _fader.Flush();
        _engine.SetCrossfade(_settings.Get(SettingsKeys.Crossfade), _settings.Get(SettingsKeys.Smooth));
    }

    private void OnLibrary(object? sender, LibraryChange change) => Post(() =>
    {
        if (!IsRestored)
            return;
        _filesChanged?.Invoke();
        _engine.OnLibraryChange(change);
    });

    private void OnAnalysis(IReadOnlyList<long> tracks, bool measurements)
    {
        if (measurements)
            OnMeasured(tracks);
    }

    private async Task RefreshMeasurementsAsync(IReadOnlyList<long> tracks)
    {
        try
        {
            await _engine.OnMeasurementsChangedAsync(tracks, _ended).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (_disposed)
        {
            // The player ends.
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            _log.LogWarning(exception, "Could not refresh measured playback gains.");
        }
    }

    private void OnAccess(object? sender, EventArgs args) => Post(CheckAccess);

    private void OnNetwork(object? sender, EventArgs args) => Post(TellNetwork);

    private void TellNetwork() => _engine.OnNetworkChanged(_network.IsConnected, _network.IsUnmetered);

    private void OnNetworkTracks() => Post(_engine.OnNetworkTracksChanged);

    private void OnNetworkTrackUnavailable(string id) => Post(() => _engine.OnNetworkTrackUnavailable(id));

    private void OnNetworkTrackAdopted(long from, long to) => Post(() => _engine.OnNetworkTrackAdopted(from, to));

    private void OnFavorites(object? sender, EventArgs args) => Post(_engine.OnDislikesChanged);

    private void OnReactions() => Post(_engine.OnTracksAnswered);

    private void OnPodcastRemoved(long show) => Post(() => _engine.PodcastRemoved(show));

    private void OnProgressTaken(Episode episode) => Post(() => _engine.EpisodeMoved(episode));

    private void OnPodcastConsent(object? sender, EventArgs args)
    {
        if (!_consents.Podcasts.Enabled)
            Post(() => _engine.RevokePodcasts());
    }

    // YouTube switched off: a video that plays from the network stops, the episodes of the feeds go on.
    private void OnVideoConsent(object? sender, EventArgs args)
    {
        if (!_consents.VideoPodcasts.Enabled)
            Post(() => _engine.RevokePodcasts(videosOnly: true));
    }

    // «Интернет-радио» switched off: the station stops at once, without the soft fade of a pause (its guard already refuses the next request).
    private void OnRadioConsent(object? sender, EventArgs args)
    {
        if (!_consents.InternetRadio.Enabled)
            Post(() =>
            {
                if (!_engine.IsRadio)
                    return;
                _fader.Drop();
                _engine.EndRadio();
            });
    }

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
