using Microsoft.Extensions.Logging;
using PocketMusic.Core.Analysis;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Library.Scanning;
using PocketMusic.Core.Library.State;
using PocketMusic.Core.Library.Ui;
using PocketMusic.Core.Metadata.Enrichment;
using PocketMusic.Core.Metadata.Outbound;
using PocketMusic.Core.Platform;

namespace PocketMusic.Core.Library.Health;

/// <summary>
/// What became of «Распознать».
/// </summary>
public enum RecognizeResult
{
    /// <summary>
    /// The track is queued out of turn; the outcome shows in the category.
    /// </summary>
    Queued,

    /// <summary>
    /// «Нет сети. Распознавание начнётся, когда появится подключение»: queued all the same.
    /// </summary>
    Offline,

    /// <summary>
    /// «Не удалось распознать трек. Укажите теги вручную»: MusicBrainz is switched off.
    /// </summary>
    Disabled,
}

/// <summary>
/// The fixes of single rows of the report: «Распознать», «В корзину», «Проверить снова».
/// </summary>
public sealed class HealthFixes : IDisposable
{
    private readonly LibraryDbWriter _writer;
    private readonly ILibraryCommands _commands;
    private readonly ITrackEnrichment? _enrichment;
    private readonly AnalysisStore? _analysis;
    private readonly ExternalServices? _services;
    private readonly INetworkStatus _network;
    private readonly TimeProvider _time;
    private readonly LibraryEvents? _events;
    private readonly HealthSignals? _signals;
    private readonly ILogger<HealthFixes>? _logger;
    private readonly ILibraryScanner? _scanner;
    private readonly SemaphoreSlim _followUp = new(1, 1);

    /// <summary>
    /// Creates the fixes.
    /// </summary>
    /// <param name="writer">
    /// The library database writer.
    /// </param>
    /// <param name="commands">
    /// The library commands (the trash).
    /// </param>
    /// <param name="enrichment">
    /// The MusicBrainz enrichment.
    /// </param>
    /// <param name="analysis">
    /// The audio analysis (fingerprints, AcoustID requests, decoding again).
    /// </param>
    /// <param name="services">
    /// The switches of the external services.
    /// </param>
    /// <param name="network">
    /// The network.
    /// </param>
    /// <param name="time">
    /// The clock.
    /// </param>
    /// <param name="events">
    /// The library events: an outcome of AcoustID hands the asked tracks to the enrichment.
    /// </param>
    /// <param name="signals">
    /// Tells the open report that a request ended.
    /// </param>
    /// <param name="logger">
    /// Log.
    /// </param>
    /// <param name="scanner">
    /// The scanner, which reads a file it could not read once more.
    /// </param>
    public HealthFixes(LibraryDbWriter writer, ILibraryCommands commands, ITrackEnrichment? enrichment, AnalysisStore? analysis,
        ExternalServices? services, INetworkStatus network, TimeProvider time, LibraryEvents? events = null, HealthSignals? signals = null,
        ILogger<HealthFixes>? logger = null, ILibraryScanner? scanner = null)
    {
        _logger = logger;
        _scanner = scanner;
        _writer = writer;
        _commands = commands;
        _enrichment = enrichment;
        _analysis = analysis;
        _services = services;
        _network = network;
        _time = time;
        _events = events;
        _signals = signals;
        if (_events is not null)
        {
            _events.AnalysisChanged += OnAnalysisChanged;
        }
    }

    /// <summary>
    /// «Распознать»: puts the track into the enrichment out of turn, also a track scanned before M2 (which has no row of the enrichment).
    /// With a fingerprint and AcoustID switched on, AcoustID is asked first, ahead of the other files; the search by tags starts only
    /// after its outcome (<see cref="FollowUpAsync"/>), with the recording AcoustID gave when it recognized the sound.
    /// </summary>
    /// <param name="trackId">
    /// The track.
    /// </param>
    /// <returns>
    /// The outcome.
    /// </returns>
    public async Task<RecognizeResult> RecognizeAsync(long trackId)
    {
        if (_services is not null && !_services.IsEnabled(OutboundProvider.MusicBrainz))
        {
            return RecognizeResult.Disabled;
        }

        var viaAcoustId = _analysis is not null && _services?.IsEnabled(OutboundProvider.AcoustID) == true;
        var now = _time.GetUtcNow().ToUnixTimeMilliseconds();
        var file = await _writer.ExecuteAsync(c =>
        {
            if (c.Scalar<long?>("SELECT file_id FROM track_file WHERE track_id = @t AND is_primary = 1", ("@t", trackId)) is not { } fileId)
            {
                return ((long Id, bool AcoustId)?)null;
            }

            var fingerprint = viaAcoustId && c.Scalar<long>(
                "SELECT count(*) FROM file_analysis WHERE file_id = @f AND fingerprint IS NOT NULL AND local_replacement = 0", ("@f", fileId)) > 0;
            if (fingerprint)
            {
                c.Execute("INSERT OR REPLACE INTO health_recognize (file_id, requested_at) VALUES (@f, @now)", ("@f", fileId), ("@now", now));
            }
            else
            {
                c.Execute("INSERT OR IGNORE INTO enrichment_item (file_id, outcome, created_at, updated_at) VALUES (@f, 'pending', @now, @now)",
                    ("@f", fileId), ("@now", now));
            }

            return (fileId, fingerprint);
        }).ConfigureAwait(false);
        if (file is null)
        {
            return RecognizeResult.Disabled;
        }

        if (file.Value.AcoustId)
        {
            await _analysis!.RecognizeAsync(file.Value.Id).ConfigureAwait(false);
        }
        else if (_enrichment is not null)
        {
            await _enrichment.SearchAgainAsync(trackId).ConfigureAwait(false);
        }

        _signals?.Raise();
        return _network.IsConnected ? RecognizeResult.Queued : RecognizeResult.Offline;
    }

    /// <summary>
    /// Hands the files whose AcoustID request of «Распознать» has an outcome to the search by tags and identifiers. Called after every
    /// change of the analysis and at the start of the app (requests survive the unload of the process).
    /// </summary>
    /// <returns>
    /// A task that completes when the files are queued.
    /// </returns>
    public async Task FollowUpAsync()
    {
        await _followUp.WaitAsync().ConfigureAwait(false);
        try
        {
            var now = _time.GetUtcNow().ToUnixTimeMilliseconds();
            var tracks = await _writer.ExecuteAsync(c =>
            {
                // Done: AcoustID answered (or is switched off, or has no key), or the file can no longer be asked about.
                var files = c.Query(
                    """
                    SELECT h.file_id FROM health_recognize h LEFT JOIN file_analysis a ON a.file_id = h.file_id
                    WHERE a.file_id IS NULL OR a.fingerprint IS NULL OR a.local_replacement = 1 OR a.lookup_requested = 0
                       OR a.acoustid_state NOT IN ('none', 'deferred')
                    """, r => r.GetInt64(0));
                var done = new List<long>();
                foreach (var file in files)
                {
                    c.Execute("DELETE FROM health_recognize WHERE file_id = @f", ("@f", file));
                    c.Execute("INSERT OR IGNORE INTO enrichment_item (file_id, outcome, created_at, updated_at) VALUES (@f, 'pending', @now, @now)",
                        ("@f", file), ("@now", now));
                    done.AddRange(c.Query("SELECT track_id FROM track_file WHERE file_id = @f AND is_primary = 1", r => r.GetInt64(0), ("@f", file)));
                }

                return done;
            }).ConfigureAwait(false);
            foreach (var track in tracks)
            {
                if (_enrichment is not null)
                {
                    await _enrichment.SearchAgainAsync(track).ConfigureAwait(false);
                }
            }

            if (tracks.Count > 0)
            {
                _signals?.Raise();
            }
        }
        finally
        {
            _followUp.Release();
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (_events is not null)
        {
            _events.AnalysisChanged -= OnAnalysisChanged;
        }
    }

    private void OnAnalysisChanged(IReadOnlyList<long> tracks, bool measurements) => _ = FollowUpSafelyAsync();

    private async Task FollowUpSafelyAsync()
    {
        try
        {
            await FollowUpAsync().ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            // The next change of the analysis or the next start tries again; the request is kept.
            _logger?.LogWarning(exception, "«Распознать» could not go on after AcoustID; it goes on at the next change.");
        }
    }

    /// <summary>
    /// «В корзину» for the tracks of broken files: 30 days in the trash, with «Отменить».
    /// </summary>
    /// <param name="trackIds">
    /// The tracks.
    /// </param>
    /// <returns>
    /// The undo.
    /// </returns>
    public Task<LibraryUndo> TrashAsync(IReadOnlyList<long> trackIds) => _commands.ChangeVisibilityAsync(trackIds, trash: true);

    /// <summary>
    /// «Проверить снова»: decodes the file again; it leaves the category once it decodes.
    /// </summary>
    /// <param name="fileId">
    /// The file.
    /// </param>
    /// <returns>
    /// A task that completes when the file is queued.
    /// </returns>
    public Task CheckAgainAsync(long fileId) => _analysis?.CheckAgainAsync(fileId) ?? Task.CompletedTask;

    /// <summary>
    /// «Проверить снова» of a file the scanner could not read (it has no track): the scanner forgets the failure and reads its folder again;
    /// a file that reads now becomes a track, one that still fails comes back to «Битые файлы».
    /// </summary>
    /// <param name="path">
    /// The file.
    /// </param>
    /// <returns>
    /// A task that completes when the folder is scanned.
    /// </returns>
    public async Task RescanAsync(string path)
    {
        await _writer.ExecuteAsync(c => c.Execute("DELETE FROM scan_skip WHERE path = @p AND code = @code", ("@p", path), ("@code", LibraryCodes.Unreadable)))
            .ConfigureAwait(false);
        _signals?.Raise();
        if (_scanner is not null && Path.GetDirectoryName(path) is { } folder)
        {
            await _scanner.RequestScanAsync(ScanScope.ForFolders([folder])).ConfigureAwait(false);
        }

        _signals?.Raise();
    }
}
