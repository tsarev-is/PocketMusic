using Microsoft.Extensions.Logging;
using PocketMusic.Core.Acquisition;
using PocketMusic.Core.Library;
using PocketMusic.Core.Metadata.Outbound;
using PocketMusic.Core.Metadata.CoverArt;
using PocketMusic.Core.Platform;

namespace PocketMusic.Core.Metadata.Enrichment;

/// <summary>
/// What the sheet «Подробнее о треке» does with the enrichment of a track.
/// </summary>
public interface ITrackEnrichment
{
    /// <summary>
    /// Raised when the state of a track changes.
    /// </summary>
    event EventHandler? Changed;

    /// <summary>
    /// Reads the state of the track's MusicBrainz row.
    /// </summary>
    /// <param name="trackId">
    /// The track.
    /// </param>
    /// <returns>
    /// The state; <see langword="null"/> when the track is not part of the enrichment and carries no MusicBrainz identifier.
    /// </returns>
    Task<EnrichmentStatus?> GetStatusAsync(long trackId);

    /// <summary>
    /// «Искать снова»: queues the track for the next portion.
    /// </summary>
    /// <param name="trackId">
    /// The track.
    /// </param>
    /// <returns>
    /// A task that completes when the track is queued.
    /// </returns>
    Task SearchAgainAsync(long trackId);

    /// <summary>
    /// Applies the candidate the owner chose.
    /// </summary>
    /// <param name="trackId">
    /// The track.
    /// </param>
    /// <param name="candidate">
    /// The candidate the owner chose, as the state offered it; it is told by its recording and edition, and applied only while the
    /// track still waits for that choice.
    /// </param>
    /// <returns>
    /// <see langword="true"/> when the candidate was applied.
    /// </returns>
    Task<bool> ChooseAsync(long trackId, EnrichmentCandidate candidate);

    /// <summary>
    /// «Оставить как есть»: the tags stay and the track is not enriched on its own any more.
    /// </summary>
    /// <param name="trackId">
    /// The track.
    /// </param>
    /// <returns>
    /// A task that completes when the choice is stored.
    /// </returns>
    Task KeepAsync(long trackId);

    /// <summary>
    /// «Включить»: switches MusicBrainz on; the tracks imported meanwhile are queued.
    /// </summary>
    void EnableMusicBrainz();

    /// <summary>
    /// «Включить»: switches Cover Art Archive on; the albums that waited for a cover are queued.
    /// </summary>
    void EnableCoverArt();
}

/// <summary>
/// Connects the enrichment to the rest of the app: schedules a portion when imported files wait, queues files again when what they
/// waited for is back (the network, a switched-on service), finishes the rewrites a killed process left, and rewrites the file of a
/// track that was playing when the player lets it go.
/// </summary>
public sealed class EnrichmentCoordinator : ITrackEnrichment, IDisposable
{
    private readonly EnrichmentStore _store;
    private readonly EnrichmentWork _work;
    private readonly CoverRefreshWork? _coverWork;
    private readonly EnrichmentEngine _engine;
    private readonly FileRewriter _rewriter;
    private readonly MaintenanceBatches _batches;
    private readonly ExternalServices _services;
    private readonly LibraryEvents _events;
    private readonly IPlayingTracks _playing;
    private readonly INetworkStatus? _network;
    private readonly IStorageAccess _storage;
    private readonly TimeProvider _time;
    private readonly ILogger<EnrichmentCoordinator> _logger;
    private readonly SemaphoreSlim _actions = new(1, 1);
    private readonly object _timerGate = new();
    private CancellationTokenSource? _retryTimer;
    private DateTimeOffset _retryAt = DateTimeOffset.MaxValue;
    // A pass over the covers of the whole collection begins anew by itself at most this often.
    private static readonly TimeSpan CoversAgain = TimeSpan.FromHours(6);

    private readonly AppPresence? _presence;
    private DateTimeOffset _coversBegan = DateTimeOffset.MinValue;
    private bool _coversWait;
    private int _started;
    private int _recovered;

    /// <summary>
    /// Creates the coordinator.
    /// </summary>
    /// <param name="store">
    /// The state of the enrichment.
    /// </param>
    /// <param name="work">
    /// The work that runs the portions.
    /// </param>
    /// <param name="engine">
    /// Enriches a file.
    /// </param>
    /// <param name="rewriter">
    /// Writes the tags into the files.
    /// </param>
    /// <param name="batches">
    /// Schedules the portions.
    /// </param>
    /// <param name="services">
    /// The switches of the external services.
    /// </param>
    /// <param name="events">
    /// Library change events.
    /// </param>
    /// <param name="playing">
    /// The track the player holds.
    /// </param>
    /// <param name="network">
    /// The state of the network.
    /// </param>
    /// <param name="storage">
    /// The state of the collection volume.
    /// </param>
    /// <param name="time">
    /// The clock.
    /// </param>
    /// <param name="logger">
    /// Log.
    /// </param>
    /// <param name="coverWork">
    /// The work that refreshes the covers.
    /// </param>
    /// <param name="presence">
    /// Whether the app is on the screen: the pass over the covers waits until it is not.
    /// </param>
    public EnrichmentCoordinator(EnrichmentStore store, EnrichmentWork work, EnrichmentEngine engine, FileRewriter rewriter, MaintenanceBatches batches,
        ExternalServices services, LibraryEvents events, IPlayingTracks playing, INetworkStatus? network, IStorageAccess storage, TimeProvider time,
        ILogger<EnrichmentCoordinator> logger, CoverRefreshWork? coverWork = null, AppPresence? presence = null)
    {
        _storage = storage;
        _time = time;
        _store = store;
        _work = work;
        _coverWork = coverWork;
        _presence = presence;
        _engine = engine;
        _rewriter = rewriter;
        _batches = batches;
        _services = services;
        _events = events;
        _playing = playing;
        _network = network;
        _logger = logger;
    }

    /// <inheritdoc />
    public event EventHandler? Changed;

    /// <summary>
    /// Starts listening (once the database is ready): settles the rewrites a killed process left and queues what waits.
    /// </summary>
    /// <param name="cancellationToken">
    /// Gives up.
    /// </param>
    /// <returns>
    /// A task that completes after the first pass.
    /// </returns>
    public async Task StartAsync(CancellationToken cancellationToken = default)
    {
        if (Interlocked.Exchange(ref _started, 1) == 1)
        {
            return;
        }

        _events.Changed += OnLibraryChanged;
        _playing.Changed += OnPlayingChanged;
        if (_presence is not null)
        {
            _presence.Changed += OnPresenceChanged;
        }

        _services.Toggled += OnServiceToggled;
        _services.CoverFromSourcesChanged += OnCoverSourcesChanged;
        _storage.Changed += OnStorageChanged;
        _engine.Changed += OnEngineChanged;
        _engine.Requeued += OnEngineRequeued;
        _engine.RetryScheduled += OnRetryScheduled;
        if (_network is not null)
        {
            _network.Changed += OnNetworkChanged;
        }

        try
        {
            await RecoverAsync(cancellationToken).ConfigureAwait(false);

            // What was queued while the app was closed or a switch was changed meanwhile is settled: a row that waits for a service that is
            // on now is queued, so that no switch needs to be toggled again for it.
            if (_services.IsEnabled(OutboundProvider.MusicBrainz))
            {
                await _store.RequeueAsync(EnrichmentOutcome.Disabled).ConfigureAwait(false);
            }

            if (_services.IsEnabled(OutboundProvider.CoverArtArchive))
            {
                await _store.RequeueCoversAsync().ConfigureAwait(false);
            }

            await QueueAsync(retryUnavailable: true).ConfigureAwait(false);
            ScheduleCovers();
        }
        catch (Exception exception) when (exception is not (OperationCanceledException or OutOfMemoryException))
        {
            _logger.LogWarning(exception, "{Code} The enrichment could not be started.", "MD-004");
        }
    }

    /// <summary>
    /// Settles the rewrites a killed process left once the volume can be read; with the volume unmounted it is tried again when the
    /// volume comes back.
    /// </summary>
    private async Task RecoverAsync(CancellationToken cancellationToken)
    {
        if (await _rewriter.RecoverAsync(cancellationToken).ConfigureAwait(false))
        {
            Volatile.Write(ref _recovered, 1);
        }

        // A rewrite that cannot be settled yet does not hold the writes of the other files.
        if (_storage.HasCollectionAccess && _storage.IsMounted)
        {
            await _rewriter.RunWaitingAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        _events.Changed -= OnLibraryChanged;
        _playing.Changed -= OnPlayingChanged;
        if (_presence is not null)
        {
            _presence.Changed -= OnPresenceChanged;
        }

        _services.Toggled -= OnServiceToggled;
        _services.CoverFromSourcesChanged -= OnCoverSourcesChanged;
        _storage.Changed -= OnStorageChanged;
        _engine.Changed -= OnEngineChanged;
        _engine.Requeued -= OnEngineRequeued;
        _engine.RetryScheduled -= OnRetryScheduled;
        if (_network is not null)
        {
            _network.Changed -= OnNetworkChanged;
        }

        lock (_timerGate)
        {
            _retryTimer?.Cancel();
            _retryTimer = null;
        }
    }

    /// <inheritdoc />
    public async Task<EnrichmentStatus?> GetStatusAsync(long trackId)
    {
        var status = await _store.GetStatusAsync(trackId).ConfigureAwait(false);

        // A track that waits while MusicBrainz is switched off says so instead of «ожидает».
        return status is { Outcome: EnrichmentOutcome.Pending } && !_services.IsEnabled(OutboundProvider.MusicBrainz)
            ? status with { Outcome = EnrichmentOutcome.Disabled }
            : status;
    }

    /// <inheritdoc />
    public async Task SearchAgainAsync(long trackId)
    {
        await _actions.WaitAsync().ConfigureAwait(false);
        try
        {
            if (await _store.GetStatusAsync(trackId).ConfigureAwait(false) is not { } status)
            {
                return;
            }

            // Only this track's remembered searches are forgotten; those of the other tracks stay.
            await _engine.ForgetSearchAsync(status.FileId).ConfigureAwait(false);
            if (await _store.RequeueFileAsync(status.FileId).ConfigureAwait(false))
            {
                Schedule();
                Changed?.Invoke(this, EventArgs.Empty);
            }
        }
        finally
        {
            _actions.Release();
        }
    }

    /// <inheritdoc />
    public async Task<bool> ChooseAsync(long trackId, EnrichmentCandidate candidate)
    {
        await _actions.WaitAsync().ConfigureAwait(false);
        try
        {
            // The sheet may be late: the state is read again, and the candidate is told by its recording and edition, not by its place in a list.
            if (await _store.GetStatusAsync(trackId).ConfigureAwait(false) is not { Outcome: EnrichmentOutcome.NeedsReview } status
                || status.Candidates.FirstOrDefault(c => c.RecordingMbid == candidate.RecordingMbid && c.ReleaseMbid == candidate.ReleaseMbid) is not { } stored)
            {
                return false;
            }

            var applied = await _engine.ChooseAsync(status.FileId, stored, CancellationToken.None).ConfigureAwait(false);
            Changed?.Invoke(this, EventArgs.Empty);
            return applied;
        }
        finally
        {
            _actions.Release();
        }
    }

    /// <inheritdoc />
    public async Task KeepAsync(long trackId)
    {
        await _actions.WaitAsync().ConfigureAwait(false);
        try
        {
            // Only a track that still waits for the choice is kept: a result that arrived meanwhile is not overwritten.
            if (await _store.GetStatusAsync(trackId).ConfigureAwait(false) is { Outcome: EnrichmentOutcome.NeedsReview } status)
            {
                await _store.KeepAsync(status.FileId).ConfigureAwait(false);
                Changed?.Invoke(this, EventArgs.Empty);
            }
        }
        finally
        {
            _actions.Release();
        }
    }

    /// <inheritdoc />
    public void EnableMusicBrainz() => _services.SetEnabled(OutboundProvider.MusicBrainz, true);

    /// <inheritdoc />
    public void EnableCoverArt() => _services.SetEnabled(OutboundProvider.CoverArtArchive, true);

    internal Task SchedulePendingAsync()
    {
        ScheduleCovers();
        return QueueAsync(retryUnavailable: false);
    }

    private void OnLibraryChanged(object? sender, LibraryChange change)
    {
        if (change.Kind == LibraryChangeKind.Added)
        {
            // New files only: what failed before waits for its own time (the pause after an outage, the network coming back), so the
            // release of a deferred move or any import does not start the requests of files that wait for a retry.
            _ = SchedulePendingAsync();
        }
        else if (change.Kind == LibraryChangeKind.Updated)
        {
            // Other tags may give LRCLIB another query: the tracks that had «текста нет» are looked at again.
            _ = QueueChangedAsync(change.TrackIds);
        }
    }

    private async Task QueueChangedAsync(IReadOnlyList<long> trackIds)
    {
        try
        {
            if (await _engine.QueueChangedLyricsAsync(trackIds).ConfigureAwait(false) > 0)
            {
                Schedule();
            }
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            _logger.LogWarning(exception, "{Code} Changed tracks could not be queued for their lyrics.", "MD-004");
        }
    }

    private void OnPlayingChanged(object? sender, EventArgs e)
    {
        _ = RunWaitingAsync();
        if (!_playing.IsPlaying)
        {
            ScheduleCovers(anew: false);
            // The metadata steps that waited for the music to stop go into the next portion.
            _ = QueueAfterPlaybackAsync();
        }
    }

    private async Task QueueAfterPlaybackAsync()
    {
        try
        {
            // The steps a portion left queued because music played are still queued: the portion is scheduled again.
            if (await _store.HasPendingAsync().ConfigureAwait(false))
            {
                Schedule();
            }
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            _logger.LogWarning(exception, "{Code} The steps that waited for the player could not be queued.", "MD-004");
        }
    }

    private void OnStorageChanged(object? sender, EventArgs e)
    {
        if (Volatile.Read(ref _recovered) == 0 && _storage.HasCollectionAccess && _storage.IsMounted)
        {
            _ = RecoverStartAsync();
        }
    }

    private async Task RecoverStartAsync()
    {
        try
        {
            await RecoverAsync(CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            _logger.LogWarning(exception, "{Code} Rewrites that were left could not be settled.", "MD-004");
        }
    }

    private void OnEngineChanged(object? sender, EventArgs e) => Changed?.Invoke(this, EventArgs.Empty);

    internal void FingerprintIdentified() => _ = QueueAsync(retryUnavailable: false);

    private void OnEngineRequeued(object? sender, EventArgs e) => Schedule();

    private void OnRetryScheduled(object? sender, DateTimeOffset at) => ArmRetry(at);

    /// <summary>
    /// Arms the timer that queues the files that waited for the service again when its pause is over.
    /// </summary>
    private void ArmRetry(DateTimeOffset at)
    {
        CancellationTokenSource timer;
        lock (_timerGate)
        {
            // MusicBrainz and LRCLIB pause apart: the timer stands at the earlier of their times, and the pass it starts arms the next.
            if (_retryTimer is not null && _retryAt <= at && _retryAt > _time.GetUtcNow())
            {
                return;
            }

            _retryTimer?.Cancel();
            timer = _retryTimer = new CancellationTokenSource();
            _retryAt = at;
        }

        _ = RetryAtAsync(at, timer.Token);
    }

    private async Task RetryAtAsync(DateTimeOffset at, CancellationToken cancellationToken)
    {
        try
        {
            var wait = at - _time.GetUtcNow();
            if (wait > TimeSpan.Zero)
            {
                await Task.Delay(wait, _time, cancellationToken).ConfigureAwait(false);
            }

            lock (_timerGate)
            {
                _retryAt = DateTimeOffset.MaxValue;
            }

            await QueueAsync(retryUnavailable: true).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Another pause replaced this one, or the coordinator ended.
        }
    }

    private void OnNetworkChanged(object? sender, EventArgs e)
    {
        if (_network?.IsConnected == true)
        {
            _ = QueueAsync(retryUnavailable: true);
            if (_network.IsUnmetered)
                ScheduleCovers(anew: false);
        }
    }

    private void OnCoverSourcesChanged(object? sender, EventArgs e)
    {
        if (_services.CoverFromSourcesEnabled)
            ScheduleCovers();
    }

    private void OnPresenceChanged()
    {
        if (_presence is { IsVisible: false })
            ScheduleCovers(anew: false);
    }

    // A pause and a network that came back only let an unfinished pass go on: beginning it anew each time read the whole collection while the owner
    // was using the app. New files and a source that was switched on are worth a new pass.
    private void ScheduleCovers(bool anew = true)
    {
        if (_coverWork is null || !_services.IsEnabled(OutboundProvider.CoverArtArchive) && !_services.CoverFromSourcesEnabled)
        {
            return;
        }

        lock (_timerGate)
        {
            if (_presence?.HoldsWork(_playing.IsPlaying) ?? _playing.IsPlaying)
            {
                _coversWait |= anew;
                return;
            }

            var now = _time.GetUtcNow();
            anew |= _coversWait || now - _coversBegan >= CoversAgain;
            _coversWait = false;
            if (anew)
            {
                _coversBegan = now;
            }
        }

        _batches.WorkAdded(_coverWork, restart: anew);
    }

    private void OnServiceToggled(object? sender, ServiceToggledEventArgs e)
    {
        if (e.Enabled)
        {
            _ = RequeueAfterSwitchAsync(e.Provider);
            if (e.Provider is OutboundProvider.CoverArtArchive or OutboundProvider.YouTubeMusic or OutboundProvider.SoundCloud or OutboundProvider.Bandcamp)
                ScheduleCovers();
        }
    }

    private async Task RequeueAfterSwitchAsync(OutboundProvider provider)
    {
        try
        {
            switch (provider)
            {
                case OutboundProvider.MusicBrainz:
                    await _store.RequeueAsync(EnrichmentOutcome.Disabled).ConfigureAwait(false);
                    await _store.RequeueCreditsAsync().ConfigureAwait(false);
                    break;
                case OutboundProvider.Lrclib:
                    // The tracks imported while LRCLIB was off go into the next portion.
                    await _engine.QueueLyricsAsync(all: true).ConfigureAwait(false);
                    break;
                case OutboundProvider.YouTubeMusic when _services.IsEnabled(OutboundProvider.Lrclib):
                    // LRCLIB alone had no words for some tracks: YouTube Music is asked about them now.
                    await _engine.QueueLyricsAsync().ConfigureAwait(false);
                    break;
                case OutboundProvider.CoverArtArchive:
                    await _store.RequeueCoversAsync().ConfigureAwait(false);
                    break;
                default:
                    return;
            }

            Changed?.Invoke(this, EventArgs.Empty);
            if (await _store.HasPendingAsync().ConfigureAwait(false))
            {
                Schedule();
            }
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            _logger.LogWarning(exception, "{Code} Files could not be queued after a service was switched on.", "MD-004");
        }
    }

    /// <summary>
    /// Schedules a portion when a file waits; a file that found no service is tried again with it, unless the pause after an outage
    /// still lasts (then a timer queues it when the pause is over).
    /// </summary>
    private async Task QueueAsync(bool retryUnavailable)
    {
        try
        {
            if (retryUnavailable)
            {
                var retryAfter = await _store.GetRetryAfterAsync().ConfigureAwait(false);
                if (_time.GetUtcNow() < retryAfter)
                {
                    ArmRetry(retryAfter);
                }
                else
                {
                    if (await _store.RequeueAsync(EnrichmentOutcome.Unavailable).ConfigureAwait(false) > 0)
                    {
                        Changed?.Invoke(this, EventArgs.Empty);
                    }

                    // The credits that waited for MusicBrainz, and those whose time is up, go into the same portion.
                    if (_services.IsEnabled(OutboundProvider.MusicBrainz))
                    {
                        await _store.RequeueCreditsAsync().ConfigureAwait(false);
                    }
                }

                // The lyrics whose pause or recheck period is over; a file that still waits for a service gets its timer.
                if (_services.IsEnabled(OutboundProvider.Lrclib))
                {
                    await _engine.QueueLyricsAsync().ConfigureAwait(false);
                    if (await _store.NextLyricsRetryAsync().ConfigureAwait(false) is { } next && next > _time.GetUtcNow())
                    {
                        ArmRetry(next);
                    }
                }
            }

            if (await _store.HasPendingAsync().ConfigureAwait(false))
            {
                Schedule();
            }
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            _logger.LogWarning(exception, "{Code} A portion of the enrichment could not be scheduled.", "MD-004");
        }
    }

    private void Schedule()
    {
        _batches.ResetCursor(EnrichmentWork.WorkName);
        _batches.WorkAdded(_work);
    }

    private async Task RunWaitingAsync()
    {
        try
        {
            await _rewriter.WriteWaitingAsync().ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            _logger.LogWarning(exception, "{Code} The waiting tags could not be written.", "MD-004");
        }
    }
}
