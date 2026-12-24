using Microsoft.Extensions.Logging;
using PocketMusic.Core.Acquisition;
using PocketMusic.Core.DataSafety.Restore;
using PocketMusic.Core.InternetRadio;
using PocketMusic.Core.Library;
using PocketMusic.Core.Library.Favorites;
using PocketMusic.Core.NetworkTracks;
using PocketMusic.Core.Platform;
using PocketMusic.Core.Playback;
using PocketMusic.Core.Playback.Car;
using PocketMusic.Core.Playback.Journal;
using PocketMusic.Core.Podcasts;
using PocketMusic.Core.Recommendations.Control;
using PocketMusic.Core.Settings;
using PocketMusic.Player;

namespace PocketMusic.Desktop.Playback;

/// <summary>
/// The stores and the signals the playback follows.
/// </summary>
/// <param name="Library">
/// The changes of the library.
/// </param>
/// <param name="Access">
/// The folder with the music.
/// </param>
/// <param name="Catalogue">
/// The tracks of the queue.
/// </param>
/// <param name="Playlists">
/// The playlists a queue is saved to.
/// </param>
/// <param name="Snapshots">
/// The saved queue.
/// </param>
/// <param name="Journal">
/// The listening journal.
/// </param>
/// <param name="ResumePoints">
/// The positions of the lists.
/// </param>
/// <param name="Excluded">
/// The session that is not counted.
/// </param>
/// <param name="Marker">
/// The mark of a preview.
/// </param>
/// <param name="Leases">
/// The files that play.
/// </param>
/// <param name="Settings">
/// The settings.
/// </param>
/// <param name="Local">
/// The settings of this computer.
/// </param>
/// <param name="Network">
/// The state of the network.
/// </param>
/// <param name="NetworkTracks">
/// The tracks outside the collection.
/// </param>
/// <param name="Podcasts">
/// The episodes.
/// </param>
/// <param name="EpisodeDownloads">
/// The downloaded episodes.
/// </param>
/// <param name="Stations">
/// The stations.
/// </param>
/// <param name="Radio">
/// The permission of the stations.
/// </param>
/// <param name="Consents">
/// The permissions of the streams.
/// </param>
/// <param name="Favorites">
/// The favourites.
/// </param>
/// <param name="Reactions">
/// The answers about tracks.
/// </param>
/// <param name="Folders">
/// The private folders of the app.
/// </param>
/// <param name="Downloads">
/// Tells when a track outside the collection has come into it.
/// </param>
internal sealed record PlaybackSources(LibraryEvents Library, IStorageAccess Access, IPlaybackCatalogue Catalogue, IPlaylistRepository Playlists,
    IPlaybackSnapshotStore Snapshots, ListeningJournal Journal, ResumePointStore ResumePoints, ExcludedSession Excluded, IPreviewMarker Marker,
    PlaybackFileLeases Leases, ISettingsStore Settings, IAppSettings Local, INetworkStatus Network, INetworkPlayback NetworkTracks, PodcastStore Podcasts,
    PodcastDownloads EpisodeDownloads, RadioStations Stations, RadioStreamGuard Radio, StreamingConsents Consents, IFavoritesService Favorites,
    TasteReactions Reactions, IAppDirectories Folders, DownloadJobStore Downloads);

/// <summary>
/// The playback of the desktop. The queue and the players live on the thread of the interface; every command waits there for the
/// saved queue of the last start.
/// </summary>
internal sealed class DesktopPlaybackService : IControlledPlayer, IPlayerVolume, IDisposable
{
    /// <summary>
    /// The key of the volume among the settings of this computer.
    /// </summary>
    public const string VolumeKey = "desktop.volume";

    private readonly PlaybackSources _sources;
    private readonly PlaybackChoices _choices;
    private readonly IAppThread _thread;
    private readonly ILogger _log;
    private readonly MpvPlayer _player;
    private readonly AppStreams _streams;
    private readonly PlaybackCoordinator _engine;
    private readonly SoftFader _fader;
    private readonly TimeProvider _clock;
    private readonly CarRequests _requests = new();
    private readonly CancellationTokenSource _lifetime = new();
    private readonly Lock _gate = new();
    private Task<PlaybackSnapshot>? _snapshot;
    private Task<RadioStation?>? _station;
    private IDisposable? _tick;
    private IDisposable? _pauseTimeout;
    private IDisposable? _fadeStep;
    private IDisposable? _crossfadeStep;
    private long _crossfadeDue = long.MaxValue;
    private TimeSpan _tickDelay;
    private IReadOnlyList<RadioStation> _favorites = [];
    private bool _restored;
    private bool _readable;
    private bool _disposed;

    /// <summary>
    /// Creates the service.
    /// </summary>
    /// <param name="sources">
    /// The stores and the signals.
    /// </param>
    /// <param name="choices">
    /// The order of the owner's choices.
    /// </param>
    /// <param name="player">
    /// The player.
    /// </param>
    /// <param name="streams">
    /// The streams of the network.
    /// </param>
    /// <param name="thread">
    /// The thread of the interface.
    /// </param>
    /// <param name="clock">
    /// The clock.
    /// </param>
    /// <param name="log">
    /// The log.
    /// </param>
    /// <param name="engineLog">
    /// The log of the queue.
    /// </param>
    public DesktopPlaybackService(PlaybackSources sources, PlaybackChoices choices, MpvPlayer player, AppStreams streams, IAppThread thread,
        TimeProvider clock, ILogger<DesktopPlaybackService> log, ILogger<PlaybackCoordinator> engineLog)
    {
        (_sources, _choices, _player, _streams, _thread, _clock, _log) = (sources, choices, player, streams, thread, clock, log);
        _readable = sources.Access is { HasCollectionAccess: true, IsMounted: true };
        var settings = sources.Settings;
        _engine = new(player, sources.Catalogue, sources.Playlists, sources.Snapshots, clock, engineLog, settings.Get(SettingsKeys.LoudnessMode),
            (double)settings.Get(SettingsKeys.Preamp), sources.Journal, sources.ResumePoints, sources.Marker, sources.Leases, () => settings.Get(SettingsKeys.Autoplay))
        {
            PreviewAddressPolicy = address => PreviewStreamPolicy.IsAllowed(address) || PreviewStreamPolicy.IsBandcamp(address)
                || PreviewStreamPolicy.IsStagedCopy(address, sources.Folders.StagingDirectory),
            RadioHost = sources.Radio,
            Podcasts = sources.Podcasts,
            Network = sources.NetworkTracks,
        };
        _engine.OnNetworkChanged(sources.Network.IsConnected, sources.Network.IsUnmetered);
        _engine.SetCrossfade(settings.Get(SettingsKeys.Crossfade), settings.Get(SettingsKeys.Smooth));
        _fader = new(clock, () => player.IsPlaying, () => player.WantsPlayback, player.SetSoftGain, () => player.Deck.LeadEntryId)
        {
            Enabled = settings.Get(SettingsKeys.SoftFades),
        };
        player.OwnerVolume = float.TryParse(sources.Local.Get(VolumeKey), System.Globalization.CultureInfo.InvariantCulture, out var volume) ? volume : 1;

        for (var index = 0; index < player.Decks.Count; index++)
            player.Decks[index].Observer = new DeckObserver(this, index);
        player.Crossfader.Started += _engine.OnCrossfadeStarted;
        // Posted: an interrupt raises this in the middle of a queue command, before the new window is installed.
        player.Crossfader.Finished += () => Post(_engine.OnCrossfadeFinished);
        player.TransitionChanged += () => ScheduleCrossfade(TimeSpan.Zero);
        streams.RadioBlock = (block, generation) => Post(() =>
        {
            if (_engine.State.Radio is { } radio)
                _engine.OnRadioTitle(IcyTitle.FromBlock(block, radio.Station.Name), generation);
        });
        _engine.StateChanged += Publish;
        _engine.Message += (sender, message) => Message?.Invoke(sender, message);

        settings.Changed += OnSettingChanged;
        sources.Library.Changed += OnLibraryChange;
        sources.Library.AnalysisChanged += OnAnalysisChanged;
        sources.Access.Changed += OnAccessChange;
        sources.Network.Changed += OnNetworkChanged;
        sources.NetworkTracks.Changed += OnNetworkTracks;
        sources.NetworkTracks.Unavailable += OnNetworkTrackUnavailable;
        sources.Downloads.NetworkTrackAdopted += OnNetworkTrackAdopted;
        sources.Consents.Podcasts.Changed += OnPodcastConsent;
        sources.Consents.VideoPodcasts.Changed += OnVideoConsent;
        sources.Podcasts.Removed += OnPodcastRemoved;
        sources.Podcasts.ProgressTaken += OnProgressTaken;
        sources.Consents.InternetRadio.Changed += OnRadioConsent;
        sources.EpisodeDownloads.Changed += OnEpisodeDownloads;
        sources.Stations.Changed += OnStations;
        sources.Favorites.Changed += OnFavorites;
        sources.Reactions.Changed += OnReactions;
    }

    /// <inheritdoc />
    public PlaybackState State { get; private set; } = PlaybackState.Empty;

    /// <inheritdoc />
    public long PositionMs => _thread.IsCurrent && _restored ? _engine.PositionMs : State.PositionMs;

    /// <summary>
    /// The volume the owner chose, from 0 to 1. Changed on the thread of the interface.
    /// </summary>
    public double Volume
    {
        get => _player.OwnerVolume;
        set
        {
            var volume = Math.Clamp(value, 0, 1);
            if (Math.Abs(volume - _player.OwnerVolume) < 0.0001)
                return;
            _player.OwnerVolume = (float)volume;
            _sources.Local.Set(VolumeKey, volume.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture));
            VolumeChanged?.Invoke();
            Moved?.Invoke();
        }
    }

    /// <summary>
    /// Raised when <see cref="Volume" /> changes.
    /// </summary>
    public event Action? VolumeChanged;

    /// <summary>
    /// Raised after a seek, with the new position.
    /// </summary>
    public event Action<long>? Sought;

    /// <inheritdoc />
    public event Action? Moved;

    /// <inheritdoc />
    public event EventHandler<PlaybackState>? StateChanged;

    /// <inheritdoc />
    public event EventHandler<PlaybackMessage>? Message;

    /// <summary>
    /// Reads the saved queue, so that the window shows it before the first command.
    /// </summary>
    /// <returns>
    /// A task that completes when the queue is there.
    /// </returns>
    public Task RestoreAsync() => Do(_ => { });

    /// <inheritdoc />
    public Task PlayContext(QueueContext context) => Select(context.Choice, engine => engine.PlayContext(context));

    /// <inheritdoc />
    public Task ReplaceQueue(QueueContext context) => Select(context.Choice, engine => engine.PlayContext(context, replace: true));

    /// <inheritdoc />
    public Task PlayNext(IReadOnlyList<long> trackIds, string? title = null) => Do(engine => engine.Insert(trackIds, next: true, title));

    /// <inheritdoc />
    public Task AddToEnd(IReadOnlyList<long> trackIds) => Do(engine => engine.Insert(trackIds, next: false));

    /// <inheritdoc />
    public Task Remove(long entryId) => Do(engine => engine.Remove(entryId));

    /// <inheritdoc />
    public Task MoveUp(long entryId) => Do(engine => engine.MoveBy(entryId, -1));

    /// <inheritdoc />
    public Task MoveDown(long entryId) => Do(engine => engine.MoveBy(entryId, 1));

    /// <inheritdoc />
    public Task Move(long entryId, int upcomingIndex) => Do(engine => engine.Move(entryId, upcomingIndex));

    /// <inheritdoc />
    public Task Clear() => Do(engine => engine.Clear());

    /// <inheritdoc />
    public Task Refill(QueueRefill refill) => Do(engine => engine.Refill(refill));

    /// <inheritdoc />
    public Task SetAutoplay(bool enabled) => Do(engine => engine.SetAutoplay(enabled));

    /// <inheritdoc />
    public Task JumpTo(long entryId) => Select(null, engine => engine.JumpTo(entryId));

    /// <inheritdoc />
    public Task Next() => Fade(SoftFadeKind.Skip, engine => engine.Next());

    /// <inheritdoc />
    public Task SkipForReaction(long entryId) => Fade(SoftFadeKind.Skip, engine => engine.SkipForReaction(entryId));

    /// <inheritdoc />
    public Task Previous() => Fade(SoftFadeKind.Skip, engine => engine.Previous());

    /// <inheritdoc />
    public Task SeekTo(long positionMs) => Fade(SoftFadeKind.Seek, engine => engine.SeekTo(Math.Max(0, positionMs)));

    /// <inheritdoc />
    public Task Play() => Fade(SoftFadeKind.Resume, engine => engine.Play());

    /// <inheritdoc />
    public Task Pause() => Fade(SoftFadeKind.Pause, engine => engine.Pause());

    /// <inheritdoc />
    public Task SetShuffle(bool enabled) => Do(engine => engine.SetShuffle(enabled));

    /// <inheritdoc />
    public Task CycleRepeat() => Do(engine => engine.SetRepeat(engine.State.Queue.NextRepeat()));

    /// <summary>
    /// Chooses the repeat mode.
    /// </summary>
    /// <param name="mode">
    /// The mode.
    /// </param>
    /// <returns>
    /// A task that completes when it is applied.
    /// </returns>
    public Task SetRepeat(RepeatMode mode) => Do(engine => engine.SetRepeat(mode));

    /// <inheritdoc />
    public Task SetLoudness(LoudnessMode mode, double preampDb = 0) => Do(engine => engine.SetLoudness(mode, preampDb));

    /// <inheritdoc />
    public Task SetSleepTimer(SleepChoice choice) => Do(engine => engine.SetTimer(choice));

    /// <inheritdoc />
    public Task CancelSleepTimer() => SetSleepTimer(SleepChoice.Off);

    /// <inheritdoc />
    public Task ShowOutputSwitcher() => Do(engine => engine.OutputSwitcherUnavailable());

    /// <inheritdoc />
    public Task Undo(Guid token) => Do(engine =>
    {
        _fader.Drop();
        engine.Undo(token);
    });

    /// <inheritdoc />
    public async Task SaveQueueAsPlaylist(string name) => await (await Ask(engine => engine.SaveQueueAsPlaylist(name)).ConfigureAwait(false)).ConfigureAwait(false);

    /// <inheritdoc />
    public async Task Rescan()
    {
        await (await Ask(engine => engine.ScanLibraryAsync()).ConfigureAwait(false)).ConfigureAwait(false);
        await Do(engine => engine.RecheckFiles()).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public Task StartPreview(PreviewItem item) => Select(item.Choice ?? _choices.Take(), engine => engine.StartPreview(item), taken: true);

    /// <inheritdoc />
    public Task ReplacePreviewStream(PreviewItem item) => Do(engine => engine.ReplacePreviewStream(item));

    /// <inheritdoc />
    public Task EndPreview(bool restore = true) => Do(engine =>
    {
        _fader.Drop();
        engine.EndPreview(restore);
    });

    /// <inheritdoc />
    public Task StartRadio(RadioStation station) => Select(null, engine => engine.StartRadio(station, _favorites));

    /// <inheritdoc />
    public Task EndRadio() => Do(engine => engine.EndRadio());

    /// <inheritdoc />
    public async Task StartEpisode(string id, PodcastSegment segment)
    {
        _choices.Take();
        var turn = _requests.Begin();
        var episodes = await _sources.Podcasts.EpisodesAsync(_lifetime.Token).ConfigureAwait(false);
        await Do(engine =>
        {
            if (!turn.IsCurrent || episodes.FirstOrDefault(episode => episode.Id == id) is not { } selected || !MayPlay(selected))
                return;
            _fader.Drop();
            engine.StartEpisode(selected, EpisodeQueue.For(episodes, segment, selected.PodcastId)
                .SkipWhile(episode => episode.Id != id).Skip(1).Where(MayPlay));
        }).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public Task EpisodeSpeed(int tenths) => Do(engine => engine.EpisodeSpeed(tenths));

    /// <inheritdoc />
    public Task ResetEpisode(string id) => Do(engine => engine.ResetEpisode(id));

    /// <inheritdoc />
    public async Task StopAndClearQueueAsync()
    {
        var writes = await Ask(engine =>
        {
            _requests.Supersede();
            _fader.Drop();
            engine.Reset();
            return engine.WaitForPendingWritesAsync();
        }).ConfigureAwait(false);
        await FlushAsync(writes).ConfigureAwait(false);
    }

    /// <summary>
    /// Stops the music and writes down where it stopped; called once, before the app ends.
    /// </summary>
    /// <returns>
    /// A task that completes when everything is written.
    /// </returns>
    public async Task ShutDownAsync()
    {
        var writes = await OnThread(() =>
        {
            _requests.Dispose();
            _sources.Excluded.Stopped();
            _fader.Drop();
            if (!_restored)
                return null;
            _engine.Pause();
            // The report of the players about the pause would come too late.
            _engine.ObservePlayer(false, PauseReason.User);
            return _engine.WaitForPendingWritesAsync();
        }).ConfigureAwait(false);
        if (writes is not null)
            await FlushAsync(writes).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        _lifetime.Cancel();
        _tick?.Dispose();
        _pauseTimeout?.Dispose();
        _fadeStep?.Dispose();
        _crossfadeStep?.Dispose();
        _sources.Settings.Changed -= OnSettingChanged;
        _sources.Library.Changed -= OnLibraryChange;
        _sources.Library.AnalysisChanged -= OnAnalysisChanged;
        _sources.Access.Changed -= OnAccessChange;
        _sources.Network.Changed -= OnNetworkChanged;
        _sources.NetworkTracks.Changed -= OnNetworkTracks;
        _sources.NetworkTracks.Unavailable -= OnNetworkTrackUnavailable;
        _sources.Downloads.NetworkTrackAdopted -= OnNetworkTrackAdopted;
        _sources.Consents.Podcasts.Changed -= OnPodcastConsent;
        _sources.Consents.VideoPodcasts.Changed -= OnVideoConsent;
        _sources.Podcasts.Removed -= OnPodcastRemoved;
        _sources.Podcasts.ProgressTaken -= OnProgressTaken;
        _sources.Consents.InternetRadio.Changed -= OnRadioConsent;
        _sources.EpisodeDownloads.Changed -= OnEpisodeDownloads;
        _sources.Stations.Changed -= OnStations;
        _sources.Favorites.Changed -= OnFavorites;
        _sources.Reactions.Changed -= OnReactions;
        _sources.Radio.Close();
        foreach (var deck in _player.Decks)
            deck.Dispose();
        _sources.Leases.Clear();
        _lifetime.Dispose();
    }

    private async Task FlushAsync(Task<bool> writes)
    {
        await writes.ConfigureAwait(false);
        await _sources.Journal.FlushAsync().ConfigureAwait(false);
        await _sources.ResumePoints.FlushAsync().ConfigureAwait(false);
    }

    // A command that chooses what plays. A later choice ends the search for an earlier one, and one that comes late does nothing.
    private Task Select(long? choice, Action<PlaybackCoordinator> command, bool taken = false)
    {
        if (choice is null && !taken)
            _choices.Take();
        else if (_choices.IsLate(choice))
            return Task.CompletedTask;
        var turn = _requests.Begin();
        return Do(engine =>
        {
            if (!turn.IsCurrent)
                return;
            // A skip, a seek or a pause that still waits for its soft fade belongs to the queue this command replaces.
            _fader.Drop();
            command(engine);
        });
    }

    /// <inheritdoc />
    public Task SetVolumeAsync(double volume) => OnThread(() => Volume = volume);

    /// <inheritdoc />
    public Task<(PlaybackState State, long PositionMs)> ReadAsync() => Ask(engine => (engine.State, engine.PositionMs));

    /// <inheritdoc />
    public Task RestAsync() => Do(engine =>
    {
        _fader.Drop();
        engine.Rest();
    });

    /// <inheritdoc />
    public async Task<bool> GoOnAsync(PlaybackSnapshot queue, bool play)
    {
        _choices.Take();
        _requests.Begin();
        var writes = await Ask(engine =>
        {
            _fader.Drop();
            return engine.GoOn(queue, play) ? engine.WaitForPendingWritesAsync() : null;
        }).ConfigureAwait(false);
        if (writes is null)
            return false;
        // It is here and may sound also when it could not be written down.
        await writes.ConfigureAwait(false);
        return true;
    }

    /// <inheritdoc />
    public async Task<bool> TakeOverAsync(PlaybackSnapshot queue)
    {
        var writes = await Ask(engine => engine.TakeOver(queue) ? engine.WaitForPendingWritesAsync() : null).ConfigureAwait(false);
        return writes is not null && await writes.ConfigureAwait(false);
    }

    private Task Do(Action<PlaybackCoordinator> command) => Ask(engine =>
    {
        command(engine);
        return true;
    });

    private async Task<T> Ask<T>(Func<PlaybackCoordinator, T> command)
    {
        var snapshot = await EnsureSnapshotAsync().ConfigureAwait(false);
        var episode = _restored ? null : await _sources.Podcasts.SessionAsync().ConfigureAwait(false);
        await _sources.Consents.Podcasts.Ready.ConfigureAwait(false);
        var station = _restored ? null : await (_station ??= ReadStationAsync()).ConfigureAwait(false);
        return await OnThread(() =>
        {
            if (!_restored)
            {
                _restored = true;
                _engine.Restore(snapshot);
                // What played when the app was closed comes back paused; its stream is not opened by itself.
                if (episode is not null && MayPlay(episode))
                    _engine.StartEpisode(episode, restore: true);
                else if (station is not null)
                    _engine.RestoreRadio(station, _favorites);
            }

            return command(_engine);
        }).ConfigureAwait(false);
    }

    private Task<T> OnThread<T>(Func<T> operation)
    {
        if (_disposed)
            return Task.FromException<T>(new ObjectDisposedException(nameof(DesktopPlaybackService)));
        if (_thread.IsCurrent)
            return Task.FromResult(operation());
        var completion = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        _thread.Post(() =>
        {
            try
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                completion.SetResult(operation());
            }
            catch (Exception exception)
            {
                completion.SetException(exception);
            }
        });
        return completion.Task;
    }

    // A pause, a skip or a seek waits for the soft fade-out; the fade-in follows it.
    private Task Fade(SoftFadeKind kind, Action<PlaybackCoordinator> command) => Do(engine =>
    {
        _fader.Run(kind, () => command(engine));
        if (!_fader.IsActive)
            return;
        _fadeStep?.Dispose();
        _fadeStep = _thread.After(TimeSpan.FromMilliseconds(FadeCurve.StepMs), FadeStep);
    });

    private void FadeStep()
    {
        if (!_disposed && _fader.Step())
            _fadeStep = _thread.After(TimeSpan.FromMilliseconds(FadeCurve.StepMs), FadeStep);
    }

    private void ScheduleCrossfade(TimeSpan? delay)
    {
        if (_disposed || delay is not { } wait)
            return;
        var due = _clock.GetTimestamp() + (long)(wait.TotalSeconds * _clock.TimestampFrequency);
        if (_crossfadeDue <= due)
            return;
        _crossfadeStep?.Dispose();
        _crossfadeDue = due;
        _crossfadeStep = _thread.After(wait, () =>
        {
            _crossfadeDue = long.MaxValue;
            if (!_disposed && _restored)
                ScheduleCrossfade(_player.Crossfader.Step());
        });
    }

    private void Publish(object? sender, PlaybackState state)
    {
        State = state;
        StateChanged?.Invoke(this, state);
        ScheduleTick();
        SchedulePauseTimeout();
    }

    private void ScheduleTick()
    {
        if (_disposed)
            return;
        if (!_restored || !_engine.NeedsTick)
        {
            _tick?.Dispose();
            _tick = null;
            return;
        }

        var delay = TimeSpan.FromMilliseconds(_engine.NeedsFastTick ? 100 : 1000);
        if (_tick is not null && _tickDelay <= delay)
            return;
        _tick?.Dispose();
        _tickDelay = delay;
        _tick = _thread.After(delay, Tick);
    }

    private void Tick()
    {
        _tick = null;
        if (_disposed || !_restored)
            return;
        CheckAccess();
        _engine.Tick();
        ScheduleCrossfade(_player.Crossfader.Step());
        ScheduleTick();
        SchedulePauseTimeout();
    }

    // A pause longer than the threshold closes the event of the journal.
    private void SchedulePauseTimeout()
    {
        if (_disposed)
            return;
        if (!_sources.Journal.IsOpenEventPaused)
        {
            _pauseTimeout?.Dispose();
            _pauseTimeout = null;
            return;
        }

        _pauseTimeout ??= _thread.After(_sources.Journal.Tuning.LongPauseThreshold + TimeSpan.FromMilliseconds(50), () =>
        {
            _pauseTimeout = null;
            if (_disposed)
                return;
            _sources.Journal.CheckPauseTimeout();
            SchedulePauseTimeout();
        });
    }

    private void Post(Action action) => _thread.Post(() =>
    {
        if (!_disposed)
            action();
    });

    private void OnSettingChanged(string key)
    {
        if (key == SettingsKeys.Crossfade.Name || key == SettingsKeys.Smooth.Name || key == SettingsKeys.SoftFades.Name)
        {
            Post(() =>
            {
                _fader.Enabled = _sources.Settings.Get(SettingsKeys.SoftFades);
                if (!_fader.Enabled)
                    _fader.Flush();
                _engine.SetCrossfade(_sources.Settings.Get(SettingsKeys.Crossfade), _sources.Settings.Get(SettingsKeys.Smooth));
            });
        }
    }

    private void OnLibraryChange(object? sender, LibraryChange change) => Post(() =>
    {
        if (_restored)
            _engine.OnLibraryChange(change);
    });

    private void OnAnalysisChanged(IReadOnlyList<long> tracks, bool measurements)
    {
        if (measurements)
            Post(() =>
            {
                if (_restored)
                    _ = RefreshMeasurementsAsync(tracks);
            });
    }

    private async Task RefreshMeasurementsAsync(IReadOnlyList<long> tracks)
    {
        try
        {
            await _engine.OnMeasurementsChangedAsync(tracks, _lifetime.Token);
        }
        catch (OperationCanceledException) when (_disposed)
        {
            // The app ends.
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            _log.LogWarning(exception, "Could not refresh measured playback gains.");
        }
    }

    private void OnAccessChange(object? sender, EventArgs args) => Post(CheckAccess);

    private void CheckAccess()
    {
        var available = _sources.Access is { HasCollectionAccess: true, IsMounted: true };
        if (available && !_readable && _restored)
            _engine.RecheckFiles();
        _readable = available;
    }

    private void OnNetworkChanged(object? sender, EventArgs args) =>
        Post(() => _engine.OnNetworkChanged(_sources.Network.IsConnected, _sources.Network.IsUnmetered));

    private void OnNetworkTracks() => Post(_engine.OnNetworkTracksChanged);

    private void OnNetworkTrackUnavailable(string id) => Post(() => _engine.OnNetworkTrackUnavailable(id));

    private void OnNetworkTrackAdopted(long from, long to) => Post(() => _engine.OnNetworkTrackAdopted(from, to));

    private void OnFavorites(object? sender, EventArgs args) => Post(_engine.OnDislikesChanged);

    private void OnReactions() => Post(_engine.OnTracksAnswered);

    private void OnPodcastConsent(object? sender, EventArgs args)
    {
        if (!_sources.Consents.Podcasts.Enabled)
            Post(() => _engine.RevokePodcasts());
    }

    // YouTube switched off: a video that plays from the network stops, the episodes of the feeds go on.
    private void OnVideoConsent(object? sender, EventArgs args)
    {
        if (!_sources.Consents.VideoPodcasts.Enabled)
            Post(() => _engine.RevokePodcasts(videosOnly: true));
    }

    private void OnPodcastRemoved(long show) => Post(() => _engine.PodcastRemoved(show));

    private void OnProgressTaken(PocketMusic.Core.Podcasts.Episode episode) => Post(() => _engine.EpisodeMoved(episode));

    private bool MayPlay(Episode episode) =>
        episode.Downloaded || (episode.Video is null ? _sources.Consents.Podcasts : _sources.Consents.VideoPodcasts).Enabled;

    private void OnRadioConsent(object? sender, EventArgs args)
    {
        if (!_sources.Consents.InternetRadio.Enabled)
            Post(() =>
            {
                if (!_engine.IsRadio)
                    return;
                _fader.Drop();
                _engine.EndRadio();
            });
    }

    private void OnEpisodeDownloads() => _ = RefreshAsync("the files of the episodes", async () =>
    {
        var paths = await _sources.Podcasts.DownloadPathsAsync().ConfigureAwait(false);
        Post(() => _engine.DownloadsChanged(paths));
    });

    private void OnStations() => _ = RefreshAsync("the favourite stations", async () =>
    {
        var favorites = await _sources.Stations.FavoritesAsync().ConfigureAwait(false);
        Post(() =>
        {
            _favorites = favorites;
            _engine.SetRadioFavorites(favorites);
        });
    });

    private async Task RefreshAsync(string what, Func<Task> read)
    {
        try
        {
            await read().ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            _log.LogWarning($"Could not read {what} ({exception.GetType().Name}).");
        }
    }

    private async Task<RadioStation?> ReadStationAsync()
    {
        RadioStation? station = null;
        await RefreshAsync("the station of the player", async () =>
        {
            await _sources.Consents.InternetRadio.Ready.ConfigureAwait(false);
            if (!_sources.Consents.InternetRadio.Enabled)
                return;
            _favorites = await _sources.Stations.FavoritesAsync().ConfigureAwait(false);
            station = await _sources.Stations.SessionAsync().ConfigureAwait(false);
        }).ConfigureAwait(false);
        return station;
    }

    // A read that failed (the database did not open) is tried again by the next command.
    private Task<PlaybackSnapshot> EnsureSnapshotAsync()
    {
        lock (_gate)
            return _snapshot is { IsFaulted: false, IsCanceled: false } ? _snapshot : _snapshot = ReadSnapshotAsync();
    }

    private async Task<PlaybackSnapshot> ReadSnapshotAsync()
    {
        await _sources.Journal.RecoverAsync().ConfigureAwait(false);
        await _sources.Marker.ClearAsync().ConfigureAwait(false);
        return await _sources.Snapshots.ReadAsync().ConfigureAwait(false);
    }

    /// <summary>
    /// Only the reports of the leading deck reach the queue. The other one tells whether the next track is ready or failed, and when
    /// the track that fades out has ended.
    /// </summary>
    private sealed class DeckObserver(DesktopPlaybackService service, int index) : IDeckObserver
    {
        private bool Leads => service._player.Deck.IsLead(index);

        public void StateChanged(PauseReason? pause)
        {
            service._player.Deck.OnState(index);
            service.ScheduleCrossfade(TimeSpan.Zero);
            if (!Leads)
                return;
            // Posted: a command of the queue changes the player in its middle.
            service.Post(() =>
            {
                service._engine.ObservePlayer(false, pause);
                service.ScheduleTick();
                service.SchedulePauseTimeout();
            });
        }

        public void Advanced(long? from, long fromPositionMs, long? to)
        {
            if (!Leads)
                return;
            var repeats = from is not null && from == to;
            service._engine.OnPositionDiscontinuity(from, fromPositionMs, to, 0, DiscontinuityKind.Transition);
            service._engine.OnMediaTransition(repeats ? to : null, repeats ? MediaTransitionReason.Repeat : MediaTransitionReason.Auto, fromPositionMs);
            service.SchedulePauseTimeout();
        }

        public void Sought(long? entry, long fromPositionMs, long toPositionMs)
        {
            if (!Leads)
                return;
            service.Post(() =>
            {
                service._engine.OnPositionDiscontinuity(entry, fromPositionMs, entry, toPositionMs, DiscontinuityKind.Seek);
                service.Sought?.Invoke(toPositionMs);
                service.Moved?.Invoke();
            });
        }

        public void Ended()
        {
            if (Leads)
                service._engine.OnEnded();
            else
                service._player.Deck.OnState(index);
            service.SchedulePauseTimeout();
        }

        public void PausedAtEnd()
        {
            if (Leads)
                service._engine.OnPauseAtEnd();
        }

        public void Failed(DeckItem item, string? error)
        {
            service._log.LogWarning($"The player could not play entry {item.EntryId}: {error}.");
            if (!Leads)
            {
                service._player.Deck.OnSideError(index);
                service.ScheduleCrossfade(TimeSpan.Zero);
                return;
            }

            var engine = service._engine;
            PlaybackIssue issue;
            if (engine.IsRadio || engine.IsPreviewing || engine.State.Episode is not null)
            {
                issue = service._streams.LastIssue ?? PlaybackIssue.DecodeFailed;
                if (engine.IsRadio && issue == PlaybackIssue.StreamExpired)
                    issue = PlaybackIssue.StationRefused;
            }
            else
            {
                issue = NetworkTrackIds.IdOf(item.Address) is not null ? PlaybackIssue.NetworkUnavailable
                    : File.Exists(item.Address) ? PlaybackIssue.DecodeFailed : PlaybackIssue.FileMissing;
            }

            engine.OnPlayerError(issue, item.EntryId, service._player.WantsPlayback);
        }
    }
}
