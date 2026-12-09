using Microsoft.Extensions.Logging;
using PocketMusic.Core.Library;
using PocketMusic.Core.Library.Data;

namespace PocketMusic.Core.Lyrics;

/// <summary>
/// Reads the lyrics fields of new and changed files in the background, one file at a time at a lowered priority, and keeps the
/// <c>lyrics</c> table (source <c>tag</c>) in step with them. A file is read again only when its modification time changes.
/// </summary>
public sealed class LyricsIndexer : IDisposable
{
    private const string TagSource = "tag";

    private readonly LibraryDbWriter _writer;
    private readonly LibraryEvents _events;
    private readonly LyricsTagReader _reader;
    private readonly LyricsRepository _repository;
    private readonly TimeProvider _clock;
    private readonly ILogger<LyricsIndexer> _logger;
    private readonly object _gate = new();
    private Task _pass = Task.CompletedTask;
    private bool _again;

    /// <summary>
    /// Creates the indexer and subscribes it to library changes.
    /// </summary>
    /// <param name="writer">
    /// The library writer.
    /// </param>
    /// <param name="events">
    /// Library changes.
    /// </param>
    /// <param name="reader">
    /// Reads the lyrics fields of a file.
    /// </param>
    /// <param name="repository">
    /// Told when lyrics change.
    /// </param>
    /// <param name="clock">
    /// Time source of <c>fetched_at</c>.
    /// </param>
    /// <param name="logger">
    /// Logger.
    /// </param>
    public LyricsIndexer(LibraryDbWriter writer, LibraryEvents events, LyricsTagReader reader, LyricsRepository repository,
        TimeProvider clock, ILogger<LyricsIndexer> logger)
    {
        _writer = writer;
        _events = events;
        _reader = reader;
        _repository = repository;
        _clock = clock;
        _logger = logger;
        _events.Changed += OnLibraryChanged;
    }

    /// <summary>
    /// Gets the number of files read so far (for tests and diagnostics).
    /// </summary>
    public int FilesRead { get; private set; }

    /// <summary>
    /// Looks at every file whose modification time differs from the last pass; runs after the current pass when one is running.
    /// </summary>
    /// <returns>
    /// A task that completes when the pass is over.
    /// </returns>
    public Task RunAsync()
    {
        lock (_gate)
        {
            if (!_pass.IsCompleted)
            {
                _again = true;
                return _pass;
            }

            _pass = Task.Factory.StartNew(PassLoopAsync, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default).Unwrap();
            return _pass;
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        _events.Changed -= OnLibraryChanged;
    }

    private void OnLibraryChanged(object? sender, LibraryChange change)
    {
        if (change.Kind is LibraryChangeKind.Added or LibraryChangeKind.Updated or LibraryChangeKind.Restored)
        {
            _ = RunAsync();
        }
    }

    private async Task PassLoopAsync()
    {
        try
        {
            Thread.CurrentThread.Priority = ThreadPriority.BelowNormal;
        }
        catch (Exception exception) when (exception is PlatformNotSupportedException or ThreadStateException)
        {
            _logger.LogDebug(exception, "The lyrics pass runs at the normal priority.");
        }

        while (true)
        {
            try
            {
                await PassAsync().ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                _logger.LogError(exception, "The lyrics pass failed.");
            }

            lock (_gate)
            {
                if (!_again)
                {
                    return;
                }

                _again = false;
            }
        }
    }

    private async Task PassAsync()
    {
        await _writer.Ready.ConfigureAwait(false);
        var due = await _writer.Database.ReadAsync(connection => connection.Query(
            """
            SELECT f.id, f.path, f.mtime, t.recording_id
            FROM file f
            JOIN track_file tf ON tf.file_id = f.id
            JOIN track t ON t.id = tf.track_id
            LEFT JOIN lyrics_probe p ON p.file_id = f.id
            WHERE f.publish_state = 'published' AND (p.mtime IS NULL OR p.mtime <> f.mtime)
            ORDER BY tf.is_primary DESC, f.id
            """,
            r => (File: r.GetInt64(0), Path: r.GetString(1), Mtime: r.GetInt64(2), Recording: r.GetInt64(3)))).ConfigureAwait(false);
        var changed = false;
        foreach (var file in due.DistinctBy(f => f.File))
        {
            var read = _reader.TryRead(file.Path);
            FilesRead++;
            if (!read.Readable)
            {
                // A file that could not be read keeps the lyrics taken from it earlier; it is tried again on the next pass.
                continue;
            }

            var lyrics = read.Lyrics;
            var now = _clock.GetUtcNow().ToUnixTimeMilliseconds();
            changed |= await _writer.ExecuteAsync(connection =>
            {
                // The writer runs the work in its own transaction. The file may have changed or moved to another recording since
                // it was read: then what was read is stale, and the next pass reads the file again.
                var same = connection.Scalar<long>(
                    """
                    SELECT count(*) FROM file f
                    JOIN track_file tf ON tf.file_id = f.id
                    JOIN track t ON t.id = tf.track_id
                    WHERE f.id = @f AND f.path = @p AND f.mtime = @m AND f.publish_state = 'published' AND t.recording_id = @r
                    """,
                    ("@f", file.File), ("@p", file.Path), ("@m", file.Mtime), ("@r", file.Recording)) > 0;
                if (!same)
                {
                    return false;
                }

                var touched = 0;
                if (lyrics is not null)
                {
                    touched = connection.Execute(
                        """
                        INSERT INTO lyrics (recording_id, plain, synced_lrc, source, fetched_at) VALUES (@r, @p, @s, @source, @now)
                        ON CONFLICT (recording_id) DO UPDATE SET plain = excluded.plain, synced_lrc = excluded.synced_lrc,
                            fetched_at = excluded.fetched_at
                        WHERE lyrics.source = @source
                        """,
                        ("@r", file.Recording), ("@p", lyrics.Plain), ("@s", lyrics.SyncedLrc), ("@source", TagSource), ("@now", now));
                }
                else
                {
                    // The tag was removed: the lyrics taken from it go too, unless the recording has another copy that may hold them.
                    touched = connection.Execute(
                        """
                        DELETE FROM lyrics WHERE recording_id = @r AND source = @source AND NOT EXISTS (
                            SELECT 1 FROM track t JOIN track_file tf ON tf.track_id = t.id WHERE t.recording_id = @r AND tf.file_id <> @f)
                        """,
                        ("@r", file.Recording), ("@source", TagSource), ("@f", file.File));
                }

                connection.Execute(
                    "INSERT INTO lyrics_probe (file_id, mtime) VALUES (@f, @m) ON CONFLICT (file_id) DO UPDATE SET mtime = excluded.mtime",
                    ("@f", file.File), ("@m", file.Mtime));
                return touched > 0;
            }).ConfigureAwait(false);
        }

        if (changed)
        {
            _repository.NotifyChanged();
        }
    }
}
