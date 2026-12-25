using Microsoft.Extensions.Logging;
using PocketMusic.Core.Acquisition;
using PocketMusic.Core.Background;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Metadata;
using PocketMusic.Core.Metadata.AcoustId;
using PocketMusic.Core.Metadata.Enrichment;
using PocketMusic.Core.Metadata.Outbound;
using PocketMusic.Core.NetworkTracks;
using PocketMusic.Core.Platform;
using PocketMusic.Core.Playback;

namespace PocketMusic.Core.Library.Health;

/// <summary>
/// «Исправлять названия и обложки» as automatic work: a pass over the library on a Wi-Fi without a tariff, while the app is not on the screen and no
/// music plays, that tidies the untidy names of each track and replaces the poor cover of each identified album. What it does stays in the report:
/// «Исправлено автоматически» with «Вернуть как было», and what is not sure in «Неаккуратные названия».
/// </summary>
/// <param name="writer">
/// The library database writer.
/// </param>
/// <param name="fixes">
/// The fixes of names.
/// </param>
/// <param name="covers">
/// The fixes of covers.
/// </param>
/// <param name="switches">
/// The switch of the work.
/// </param>
/// <param name="calm">
/// The moments when the app is not on the screen, no music plays and the network costs nothing.
/// </param>
/// <param name="logger">
/// Log.
/// </param>
/// <param name="rewriter">
/// Writes the fixes that waited for a file; only here, where the conditions of the work hold.
/// </param>
/// <param name="lookups">
/// Asks AcoustID about the files this pass waits for, under the same conditions.
/// </param>
public sealed class TidyWork(LibraryDbWriter writer, TidyFixes fixes, TidyCovers covers, BackgroundSwitches switches, BackgroundCalm calm,
    ILogger<TidyWork> logger, FileRewriter? rewriter = null, AcoustIdWork? lookups = null) : IMaintenanceWork
{
    /// <summary>
    /// The name of the work and of its cursor. It sorts after the works that came before it, so that their jobs keep their numbers.
    /// </summary>
    public const string WorkName = "whole-library-tidy";

    /// <summary>
    /// The diagnostic code of a failure of the pass.
    /// </summary>
    internal static readonly EventId FailureCode = new(0, "MD-006");

    /// <inheritdoc />
    public string Name => WorkName;

    /// <inheritdoc />
    public MaintenanceConstraints Constraints { get; } = new(MaintenanceNetwork.Unmetered);

    /// <summary>
    /// Raised when the pass found nothing more to tidy: the albums may be gathered by the names it left.
    /// </summary>
    public event Action? Drained;

    private bool MayWork => switches.Tidy && calm.IsCalm;

    /// <inheritdoc />
    public async Task PrepareAsync(CancellationToken cancellationToken)
    {
        if (rewriter is null || !MayWork)
        {
            return;
        }

        try
        {
            await rewriter.RunWaitingAsync(cancellationToken, () => MayWork).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not (OperationCanceledException or OutOfMemoryException))
        {
            logger.LogWarning(FailureCode, exception, "The waiting tags could not be written.");
        }
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<long>> NextAsync(long? after, int count, CancellationToken cancellationToken)
    {
        if (!MayWork)
        {
            return [];
        }

        await writer.Ready.WaitAsync(cancellationToken).ConfigureAwait(false);
        var next = await writer.Database.ReadAsync(c =>
        {
            var start = after ?? 0;
            var names = TidyNames.Read(c).Where(candidate => candidate.Due).Select(candidate => candidate.FileId);
            var albums = TidyCovers.Candidates(c).Select(candidate => candidate.FileId);
            return (IReadOnlyList<long>)names.Concat(albums).Where(id => id > start).Distinct().Order().Take(count).ToList();
        }, cancellationToken).ConfigureAwait(false);
        if (next.Count == 0)
        {
            if (lookups is not null)
            {
                // The answers bring their files back to the pass.
                await lookups.RunTidyAsync(() => MayWork, cancellationToken).ConfigureAwait(false);
            }

            Drained?.Invoke();
        }

        return next;
    }

    /// <inheritdoc />
    public async Task ProcessAsync(long item, CancellationToken cancellationToken)
    {
        if (!MayWork)
        {
            return;
        }

        var intent = OutboundIntent.AutomaticEnrichment(() => calm.IsCalm, wifiOnly: true);
        try
        {
            await fixes.TidyAsync(item, intent, cancellationToken, () => MayWork).ConfigureAwait(false);
            var release = await writer.Database.ReadAsync(c => c.Scalar<long?>(
                "SELECT t.release_id FROM track_file tf JOIN track t ON t.id = tf.track_id WHERE tf.file_id = @f ORDER BY tf.is_primary DESC LIMIT 1",
                ("@f", item)), cancellationToken).ConfigureAwait(false);
            if (release is { } album && MayWork)
            {
                await covers.CheckAsync(album, intent, cancellationToken, () => MayWork).ConfigureAwait(false);
            }
        }
        catch (PlaybackDeferredException)
        {
            // Music began or the app came to the screen: the file keeps its turn for the next pass.
        }
        catch (Exception exception) when (exception is not (OperationCanceledException or OutOfMemoryException))
        {
            // One file never stops the pass.
            logger.LogWarning(FailureCode, exception, $"The names of file {item} were not tidied.");
        }
    }
}

/// <summary>
/// Schedules the tidy pass and, after it, the pass that gathers albums: when files arrive, when AcoustID answered about a file the pass waits for, when the switch is
/// turned on or a service it asks is turned on or off, and now and then when the app leaves the screen or the music stops. The pass itself waits for its conditions.
/// </summary>
public sealed class TidyCoordinator : IDisposable
{
    // A pass over the whole library begins anew by itself at most this often.
    private static readonly TimeSpan Again = TimeSpan.FromHours(6);

    private readonly TidyWork _work;
    private readonly MaintenanceBatches _batches;
    private readonly BackgroundSwitches _switches;
    private readonly ExternalServices _services;
    private readonly LibraryEvents _events;
    private readonly LibraryDbWriter _writer;
    private readonly IPlayingTracks _playing;
    private readonly AppPresence? _presence;
    private readonly TimeProvider _time;
    private readonly ILogger<TidyCoordinator> _logger;
    private readonly FileRewriter? _rewriter;
    private readonly IUploadingFiles? _uploads;
    private readonly AlbumRegroupWork? _albumWork;
    private readonly AlbumRegroups? _albums;
    private readonly PlaybackFileLeases? _leases;
    private readonly EnrichmentWork? _enrichment;
    private readonly object _gate = new();
    private DateTimeOffset _began = DateTimeOffset.MinValue;
    private bool _owed;
    private int _started;

    /// <summary>
    /// Creates the coordinator.
    /// </summary>
    /// <param name="work">
    /// The pass.
    /// </param>
    /// <param name="batches">
    /// Schedules automatic work.
    /// </param>
    /// <param name="switches">
    /// The switch of the pass.
    /// </param>
    /// <param name="services">
    /// The switches of the external services.
    /// </param>
    /// <param name="events">
    /// Library change events.
    /// </param>
    /// <param name="writer">
    /// The library database writer.
    /// </param>
    /// <param name="playing">
    /// Whether music plays.
    /// </param>
    /// <param name="time">
    /// The clock.
    /// </param>
    /// <param name="logger">
    /// Log.
    /// </param>
    /// <param name="presence">
    /// Whether the app is on the screen.
    /// </param>
    /// <param name="rewriter">
    /// Writes the tags and the names that wait for a file a peer was receiving.
    /// </param>
    /// <param name="uploads">
    /// The files peers receive.
    /// </param>
    /// <param name="albumWork">
    /// The pass that gathers albums.
    /// </param>
    /// <param name="albums">
    /// Carries out what the owner chose as soon as the files are free.
    /// </param>
    /// <param name="leases">
    /// The files the player has open.
    /// </param>
    /// <param name="enrichment">
    /// The work that asks what the songs are; the albums go on after it.
    /// </param>
    public TidyCoordinator(TidyWork work, MaintenanceBatches batches, BackgroundSwitches switches, ExternalServices services, LibraryEvents events,
        LibraryDbWriter writer, IPlayingTracks playing, TimeProvider time, ILogger<TidyCoordinator> logger, AppPresence? presence = null,
        FileRewriter? rewriter = null, IUploadingFiles? uploads = null, AlbumRegroupWork? albumWork = null, AlbumRegroups? albums = null,
        PlaybackFileLeases? leases = null, EnrichmentWork? enrichment = null)
    {
        _enrichment = enrichment;
        _leases = leases;
        _albumWork = albumWork;
        _albums = albums;
        _rewriter = rewriter;
        _uploads = uploads;
        _work = work;
        _batches = batches;
        _switches = switches;
        _services = services;
        _events = events;
        _writer = writer;
        _playing = playing;
        _time = time;
        _logger = logger;
        _presence = presence;
    }

    /// <summary>
    /// Starts listening and asks for a pass.
    /// </summary>
    public void Start()
    {
        if (Interlocked.Exchange(ref _started, 1) == 1)
        {
            return;
        }

        _events.Changed += OnLibraryChanged;
        _events.AnalysisChanged += OnAnalysisChanged;
        _switches.Changed += OnSwitchChanged;
        _services.Toggled += OnServiceToggled;
        _playing.Changed += OnPlayingChanged;
        _work.Drained += ScheduleAlbums;
        if (_enrichment is not null)
        {
            // The albums do not look at a song that waits for an answer.
            _enrichment.Drained += ScheduleAlbums;
        }

        if (_leases is not null)
        {
            _leases.Released += OnTransferEnded;
        }

        if (_presence is not null)
        {
            _presence.Changed += OnPresenceChanged;
        }

        if (_uploads is not null)
        {
            _uploads.TransferEnded += OnTransferEnded;
        }

        Schedule(anew: true);
    }

    /// <inheritdoc />
    public void Dispose()
    {
        _events.Changed -= OnLibraryChanged;
        _events.AnalysisChanged -= OnAnalysisChanged;
        _switches.Changed -= OnSwitchChanged;
        _services.Toggled -= OnServiceToggled;
        _playing.Changed -= OnPlayingChanged;
        _work.Drained -= ScheduleAlbums;
        if (_enrichment is not null)
        {
            _enrichment.Drained -= ScheduleAlbums;
        }

        if (_leases is not null)
        {
            _leases.Released -= OnTransferEnded;
        }

        if (_presence is not null)
        {
            _presence.Changed -= OnPresenceChanged;
        }

        if (_uploads is not null)
        {
            _uploads.TransferEnded -= OnTransferEnded;
        }
    }

    private void OnLibraryChanged(object? sender, LibraryChange change)
    {
        if (change.Kind == LibraryChangeKind.Added)
        {
            _ = FilesArrivedAsync(change.TrackIds);
        }
    }

    // A file the pass itself renamed is announced like a new one: it is no reason to begin the pass anew.
    private async Task FilesArrivedAsync(IReadOnlyList<long> tracks)
    {
        try
        {
            if (tracks.Count > 500 || await _writer.Database.ReadAsync(c => c.Scalar<long>(
                    $"""
                    SELECT EXISTS (SELECT 1 FROM track_file tf WHERE tf.track_id IN ({string.Join(',', tracks)})
                        AND NOT EXISTS (SELECT 1 FROM tidy_name x WHERE x.file_id = tf.file_id AND x.state <> 'waiting'))
                    """)).ConfigureAwait(false) == 1)
            {
                Schedule(anew: true);
            }
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            _logger.LogWarning(TidyWork.FailureCode, exception, "The tidy pass could not be scheduled.");
        }
    }

    // A peer or the player let go of a file. What the owner asked for is written at once; the fixes of the automatic work wait for its next pass, which
    // looks at the screen, the player, the network and the switch.
    private void OnTransferEnded() => _ = WriteWaitingAsync();

    private async Task WriteWaitingAsync()
    {
        try
        {
            if (_rewriter is not null)
            {
                await _rewriter.WriteWaitingAsync().ConfigureAwait(false);
            }

            await RunChosenAsync().ConfigureAwait(false);
            Schedule(anew: false);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            _logger.LogWarning(TidyWork.FailureCode, exception, "The waiting tags could not be written.");
        }
    }

    // The owner chose an edition while a track of it played or a peer received it: it does not wait for a pass.
    private async Task RunChosenAsync()
    {
        if (_albums is null)
        {
            return;
        }

        try
        {
            await _albums.RunPlannedAsync(ownerOnly: true, null, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            _logger.LogWarning(TidyWork.FailureCode, exception, "The chosen album could not be gathered.");
        }
    }

    // AcoustID answered: the files the pass waits for go on.
    private void OnAnalysisChanged(IReadOnlyList<long> tracks, bool measurements) => _ = WaitingAnsweredAsync();

    private async Task WaitingAnsweredAsync()
    {
        try
        {
            if (await _writer.Database.ReadAsync(c => c.Scalar<long>(
                    """
                    SELECT EXISTS (SELECT 1 FROM tidy_name x JOIN file_analysis a ON a.file_id = x.file_id
                        WHERE x.state = 'waiting' AND a.acoustid_state NOT IN ('none', 'deferred'))
                    """)).ConfigureAwait(false) == 1)
            {
                Schedule(anew: true);
            }
            else
            {
                ScheduleAlbums();
            }
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            _logger.LogWarning(TidyWork.FailureCode, exception, "The tidy pass could not be scheduled.");
        }
    }

    private void OnSwitchChanged()
    {
        if (_switches.Tidy)
        {
            Schedule(anew: true);
        }
        else
        {
            _ = StopWaitingAsync();
        }
    }

    // Nobody comes back for the files that wait for AcoustID once the work is off: the report offers them as they are.
    private async Task StopWaitingAsync()
    {
        try
        {
            await _writer.ExecuteAsync(c => c.Execute(
                """
                UPDATE file_analysis SET lookup_requested = 0, lookup_tidy = 0 WHERE lookup_tidy = 1;
                DELETE FROM tidy_name WHERE state = 'waiting';
                """)).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            _logger.LogWarning(TidyWork.FailureCode, exception, "The waiting files of the tidy pass were not released.");
        }
    }

    private void OnServiceToggled(object? sender, ServiceToggledEventArgs e)
    {
        // A service switched off has no answers to wait for: the rules over the tags go on without it.
        if (e.Provider is OutboundProvider.AcoustID or OutboundProvider.MusicBrainz or OutboundProvider.CoverArtArchive)
        {
            Schedule(anew: true);
        }
    }

    private void OnPlayingChanged(object? sender, EventArgs e)
    {
        // Another track may play now: the one the chosen album waited for is free.
        _ = RunChosenAsync();
        if (!_playing.IsPlaying)
        {
            Schedule(anew: false);
        }
    }

    private void OnPresenceChanged()
    {
        if (_presence is { IsVisible: false })
        {
            Schedule(anew: false);
        }
    }

    // A reason of its own begins the pass anew; the app that leaves the screen or the music that stops only let it go on, or begin it when it has
    // not run for a while.
    private void Schedule(bool anew)
    {
        if (!_switches.Tidy)
        {
            return;
        }

        lock (_gate)
        {
            if (IsHeld)
            {
                _owed |= anew;
                return;
            }

            var now = _time.GetUtcNow();
            anew |= _owed || now - _began >= Again;
            _owed = false;
            if (anew)
            {
                _began = now;
            }
        }

        _batches.WorkAdded(_work, restart: anew);
    }

    // The pass over the albums finds by itself what changed: it needs no cursor and is never begun anew.
    private void ScheduleAlbums()
    {
        if (_albumWork is not null && _switches.Tidy && !IsHeld)
        {
            _batches.WorkAdded(_albumWork);
        }
    }

    private bool IsHeld => _presence?.HoldsWork(_playing.IsPlaying) ?? _playing.IsPlaying;
}
