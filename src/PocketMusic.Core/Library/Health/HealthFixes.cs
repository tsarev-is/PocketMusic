using Microsoft.Extensions.Logging;
using PocketMusic.Core.Analysis;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Library.Layout;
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
    /// <summary>
    /// Selects the file of the library at the path that follows, in whatever state: also a missing one may be back there.
    /// </summary>
    internal const string TrackFileSql = "SELECT 1 FROM file WHERE file.path = ";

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
    private readonly IPublishFileSystem? _files;
    private readonly IAppDirectories? _directories;
    private readonly SemaphoreSlim _followUp = new(1, 1);
    private readonly HashSet<string> _trashed = new(StringComparer.Ordinal);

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
    /// <param name="files">
    /// File operations of the collection: «В корзину» of a file the scanner could not read.
    /// </param>
    /// <param name="directories">
    /// The private folders, where such a file waits for «Отменить».
    /// </param>
    /// <param name="storage">
    /// Where the collection is: nothing is moved out of it through a link.
    /// </param>
    public HealthFixes(LibraryDbWriter writer, ILibraryCommands commands, ITrackEnrichment? enrichment, AnalysisStore? analysis,
        ExternalServices? services, INetworkStatus network, TimeProvider time, LibraryEvents? events = null, HealthSignals? signals = null,
        ILogger<HealthFixes>? logger = null, ILibraryScanner? scanner = null, IPublishFileSystem? files = null, IAppDirectories? directories = null,
        IStorageAccess? storage = null)
    {
        _files = files is not null && storage is not null ? CollectionFileSystem.Of(files, storage) : files;
        _directories = directories;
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
                return ((long Id, IReadOnlyList<long>? AcoustId)?)null;
            }

            var fingerprint = viaAcoustId && c.Scalar<long>(
                "SELECT count(*) FROM file_analysis WHERE file_id = @f AND fingerprint IS NOT NULL AND local_replacement = 0", ("@f", fileId)) > 0;
            if (fingerprint)
            {
                // The request and the authorization of AcoustID commit together: a request without it would be taken for answered and
                // start the search by tags before AcoustID, and an authorization without the request would never hand on to the search.
                c.Execute("INSERT OR REPLACE INTO health_recognize (file_id, requested_at) VALUES (@f, @now)", ("@f", fileId), ("@now", now));
                return (fileId, AnalysisStore.Authorize(c, fileId) ?? []);
            }
            else
            {
                c.Execute("INSERT OR IGNORE INTO enrichment_item (file_id, outcome, created_at, updated_at) VALUES (@f, 'pending', @now, @now)",
                    ("@f", fileId), ("@now", now));
            }

            return (fileId, null);
        }).ConfigureAwait(false);
        if (file is null)
        {
            return RecognizeResult.Disabled;
        }

        if (file.Value.AcoustId is { } tracks)
        {
            _analysis!.Announce(tracks);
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
            _logger?.LogWarning(exception, "Recognize could not go on after AcoustID; it goes on at the next change.");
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
    /// «В корзину» of a file the scanner could not read (it has no track): the file leaves the collection for a private folder, «Отменить»
    /// puts it back, and it is deleted once «Отменить» is gone.
    /// </summary>
    /// <param name="path">
    /// The file.
    /// </param>
    /// <returns>
    /// «Отменить», or <see langword="null"/> when the file is gone or cannot be moved.
    /// </returns>
    public async Task<LibraryUndo?> TrashFileAsync(string path)
    {
        // Copying and hashing a large file from a card takes seconds: not on the thread of the screen.
        if (_files is not { } files || _directories is not { } directories
            || await Task.Run(() => KeepAsync(files, directories, path)).ConfigureAwait(false) is not { } folder)
        {
            return null;
        }

        await _writer.ExecuteAsync(c => c.Execute("DELETE FROM scan_skip WHERE path = @p", ("@p", path))).ConfigureAwait(false);
        _signals?.Raise();
        return new LibraryUndo(async () =>
        {
            await Task.Run(() =>
            {
                // From here on the copy may be the only one left, so the clean-up leaves it until the file is back in its place.
                File.Move(Path.Combine(folder, PlaceFile), Path.Combine(folder, ReturnFile));
                PutBack(files, Path.Combine(folder, KeptFile), path);
                Forget(folder);
            }).ConfigureAwait(false);
            await RescanAsync(path).ConfigureAwait(false);
        }, () => Forget(folder));
    }

    /// <summary>
    /// Puts back the files whose «Отменить» failed or was cut off by the end of the process (at the start of the app). A file that still
    /// cannot be put back is kept for the next start.
    /// </summary>
    /// <returns>
    /// A task that completes when every such file was tried.
    /// </returns>
    public async Task RecoverAsync()
    {
        if (_files is not { } files || _directories is not { } directories)
        {
            return;
        }

        foreach (var path in await Task.Run(() => PutBackLeft(files, TrashRoot(directories))).ConfigureAwait(false))
        {
            await RescanAsync(path).ConfigureAwait(false);
        }
    }

    // The parts of a folder of the trash: the copy, and the place the file had. The place is renamed once «Отменить» is asked for.
    private const string KeptFile = "file";
    private const string PlaceFile = "place";
    private const string ReturnFile = "return-to";

    private static string TrashRoot(IAppDirectories directories) => Path.Combine(directories.NoBackupDirectory, "health-trash");

    private List<string> PutBackLeft(IPublishFileSystem files, string root)
    {
        var back = new List<string>();
        foreach (var folder in Directory.Exists(root) ? Directory.GetDirectories(root) : [])
        {
            var place = Path.Combine(folder, ReturnFile);
            lock (_trashed)
            {
                if (_trashed.Contains(folder) || !File.Exists(place))
                {
                    continue;
                }
            }

            try
            {
                var path = File.ReadAllText(place);
                PutBack(files, Path.Combine(folder, KeptFile), path);
                DeleteFolder(folder);
                back.Add(path);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                _logger?.LogWarning(exception, $"A file could not be put back from the trash of the report. Folder: {Path.GetFileName(folder)};");
            }
        }

        return back;
    }

    // Moves a file into a folder of the trash; null when the file is gone or cannot be moved.
    private async Task<string?> KeepAsync(IPublishFileSystem files, IAppDirectories directories, string path)
    {
        // The row of the list tells of the file the scan could not read. Another one that has its place by now is not thrown away for it.
        var rejected = await _writer.Database.ReadAsync(c => c.Query("SELECT size, mtime FROM scan_skip WHERE path = @p",
            r => new FileStamp(r.GetInt64(0), r.GetInt64(1)), ("@p", path))).ConfigureAwait(false);
        if (files.GetStamp(path) is not { } stamp || rejected is [var read] && read != stamp)
        {
            return null;
        }

        var root = TrashRoot(directories);
        string folder;
        lock (_trashed)
        {
            // A folder no «Отменить» waits for is left by an earlier process; one whose «Отменить» failed holds the only copy of the file.
            if (Directory.Exists(root))
            {
                foreach (var left in Directory.GetDirectories(root)
                    .Where(dir => !_trashed.Contains(dir) && !File.Exists(Path.Combine(dir, ReturnFile))))
                {
                    DeleteFolder(left);
                }
            }

            folder = Path.Combine(root, Guid.NewGuid().ToString("N"));
            _trashed.Add(folder);
        }

        var kept = Path.Combine(folder, KeptFile);
        try
        {
            files.CreateDirectory(folder);
            files.Copy(path, kept, null, CancellationToken.None);
            if (files.ComputeSha256(kept) != files.ComputeSha256(path))
            {
                throw new IOException("The copy differs from the file.");
            }

            File.WriteAllText(Path.Combine(folder, PlaceFile), path);

            // The list may be older than a scan that made a track of the file, and one may end during the copying. A scan and a
            // publication write in this same queue, so nothing comes between the question and the deletion.
            await _writer.ExecuteAsync(c =>
            {
                if (c.Scalar<long>($"SELECT EXISTS ({TrackFileSql}@p)", ("@p", path)) != 0)
                {
                    throw new IOException("The file belongs to a track.");
                }

                if (files.GetStamp(path) != stamp)
                {
                    throw new IOException("The file changed while it was copied.");
                }

                files.Delete(path);
            }).ConfigureAwait(false);
            return folder;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            _logger?.LogInformation($"A file the scanner could not read was not moved to the trash ({exception.GetType().Name}).");
            Forget(folder);
            return null;
        }
    }

    // The file gets its name only once it is whole, and never takes the place of another file. A failure is told by the screen; the kept copy stays.
    private static void PutBack(IPublishFileSystem files, string kept, string path)
    {
        var part = HiddenName.Beside(path, ".pocketmusic.part");
        try
        {
            if (files.FileExists(path) && files.ComputeSha256(path) == files.ComputeSha256(kept))
            {
                // The process ended between the return of the file and the end of its copy.
                return;
            }

            files.CreateDirectory(Path.GetDirectoryName(path)!);
            files.Copy(kept, part, null, CancellationToken.None);
            if (files.ComputeSha256(part) != files.ComputeSha256(kept))
            {
                throw new IOException("The copy differs from the file.");
            }

            files.Move(part, files.FileExists(path) ? LibraryLayout.NextFreePath(path, files.FileExists) : path);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            files.Delete(part);
            throw;
        }
    }

    private void Forget(string folder)
    {
        lock (_trashed)
        {
            _trashed.Remove(folder);
        }

        DeleteFolder(folder);
    }

    private void DeleteFolder(string folder)
    {
        try
        {
            Directory.Delete(folder, recursive: true);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            _logger?.LogDebug(exception, "A folder of the trash of the report could not be deleted.");
        }
    }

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
