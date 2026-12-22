using System.Threading.Channels;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;
using PocketMusic.Core.Search.Index;

namespace PocketMusic.Core.Library.Data;

/// <summary>
/// The only write path into the library database: one consumer of a queue, one connection, every operation in its own
/// <c>BEGIN IMMEDIATE</c> transaction. Callers never touch the writing connection directly.
/// </summary>
public sealed class LibraryDbWriter : IAsyncDisposable
{
    private const int CheckpointAttempts = 3;

    // Changed rows after which the statistics of the queries are looked at again.
    private const long RowsPerLook = 5_000;
    private static readonly TimeSpan CheckpointRetryDelay = TimeSpan.FromMilliseconds(100);

    private readonly LibraryDatabase _database;
    private readonly ILogger<LibraryDbWriter> _logger;
    private readonly Channel<WriteItem> _queue = Channel.CreateUnbounded<WriteItem>(new UnboundedChannelOptions { SingleReader = true });
    private readonly Lock _startLock = new();
    private TaskCompletionSource _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private Task? _consumer;
    private readonly Action<SqliteConnection>[] _afterWrite;
    private long _listeningRevision;
    private long _generation;
    private bool _artistNames;
    private readonly LibraryEvents? _events;

    /// <summary>
    /// Version of the library and listening journal for cached reports. Playback progress
    /// checkpoints leave this unchanged until the play closes.
    /// </summary>
    internal long ListeningRevision => Interlocked.Read(ref _listeningRevision);

    /// <summary>
    /// Counts the database files this writer has stood over: it grows when a restore puts another one in place. A work that reads for long
    /// and writes later compares it inside its write, which never runs beside the switch.
    /// </summary>
    internal long Generation => Interlocked.Read(ref _generation);

    public LibraryDbWriter(LibraryDatabase database, ILogger<LibraryDbWriter> logger, IEnumerable<Action<SqliteConnection>>? afterWrite = null,
        LibraryEvents? events = null)
    {
        _database = database;
        _logger = logger;
        _afterWrite = afterWrite?.ToArray() ?? [];
        _events = events;
    }

    /// <summary>
    /// Completes once the schema has been brought to the current version by <see cref="MigrateAsync"/>.
    /// </summary>
    public Task Ready
    {
        get
        {
            lock (_startLock)
            {
                return _ready.Task;
            }
        }
    }

    /// <summary>
    /// The database this writer writes to.
    /// </summary>
    public LibraryDatabase Database => _database;

    /// <summary>
    /// Applies pending migrations on the writing connection; each script runs in its own transaction.
    /// </summary>
    /// <param name="migrations">
    /// The migration runner.
    /// </param>
    /// <param name="cancellationToken">
    /// Stops before the next script.
    /// </param>
    /// <param name="afterMigration">
    /// Optional cleanup on the writing connection before readers and background jobs are released.
    /// </param>
    /// <returns>
    /// A task that completes when the schema is current; <see cref="Ready"/> completes with it.
    /// </returns>
    public async Task MigrateAsync(IMigrationRunner migrations, CancellationToken cancellationToken = default,
        Action<SqliteConnection>? afterMigration = null)
    {
        TaskCompletionSource readySource;
        lock (_startLock)
        {
            if (_ready.Task.IsFaulted || _ready.Task.IsCanceled)
            {
                _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
            }

            readySource = _ready;
        }

        try
        {
            await EnqueueAsync<bool>(async connection =>
            {
                await migrations.ApplyAsync(connection, cancellationToken).ConfigureAwait(false);
                _artistNames = Indexing.ArtistMerge.Available(connection);
                afterMigration?.Invoke(connection);
                return true;
            }, cancellationToken).ConfigureAwait(false);
            readySource.TrySetResult();

            // The first look at the statistics does not wait for the next change of the library.
            _queue.Writer.TryWrite(new WriteItem(_ => Task.CompletedTask, _ => { }));
        }
        catch (Exception exception)
        {
            readySource.TrySetException(exception);
            throw;
        }
    }

    /// <summary>
    /// Runs <paramref name="work"/> in one write transaction; an exception rolls it back and is rethrown to the caller.
    /// </summary>
    /// <typeparam name="T">
    /// Type of the result.
    /// </typeparam>
    /// <param name="work">
    /// Statements to run on the writing connection.
    /// </param>
    /// <param name="cancellationToken">
    /// Cancels the operation while it waits in the queue.
    /// </param>
    /// <returns>
    /// The result of <paramref name="work"/> after the commit.
    /// </returns>
    public Task<T> ExecuteAsync<T>(Func<SqliteConnection, T> work, CancellationToken cancellationToken = default) =>
        WriteAsync(work, cancellationToken, playbackCheckpoint: false);

    private async Task<T> WriteAsync<T>(Func<SqliteConnection, T> work, CancellationToken cancellationToken, bool playbackCheckpoint)
    {
        var committed = await EnqueueAsync(connection =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            using var transaction = connection.BeginTransaction(deferred: false);
            var result = work(connection);

            var affected = _artistNames ? Indexing.ArtistMerge.Flush(connection, _logger) : [];
            foreach (var flush in _afterWrite) flush(connection);

            // The search entries of what this transaction changed are written with it, so they never lag behind the library.
            if (!SearchIndexWriter.Flush(connection))
            {
                _logger.LogWarning("The search index could not be updated and is marked for a rebuild.");
            }

            transaction.Commit();
            if (!playbackCheckpoint) Interlocked.Increment(ref _listeningRevision);
            return Task.FromResult((result, affected));
        }, cancellationToken).ConfigureAwait(false);
        // Observers can enqueue further writes without blocking the writer's consumer.
        if (committed.affected.Count != 0)
            _events?.Raise(new LibraryChange(committed.affected, LibraryChangeKind.Updated));
        return committed.result;
    }

    /// <summary>
    /// Runs <paramref name="work"/> in one write transaction.
    /// </summary>
    /// <param name="work">
    /// Statements to run on the writing connection.
    /// </param>
    /// <param name="cancellationToken">
    /// Cancels the operation while it waits in the queue.
    /// </param>
    /// <returns>
    /// A task that completes after the commit.
    /// </returns>
    public Task ExecuteAsync(Action<SqliteConnection> work, CancellationToken cancellationToken = default) =>
        WriteAsync(work, cancellationToken, playbackCheckpoint: false);

    /// <summary>
    /// Persists transient playback progress without expiring listening reports. Use the regular
    /// write path for event closure and changes to the library.
    /// </summary>
    internal Task SavePlaybackCheckpointAsync(Action<SqliteConnection> work, CancellationToken cancellationToken = default) =>
        WriteAsync(work, cancellationToken, playbackCheckpoint: true);

    private Task WriteAsync(Action<SqliteConnection> work, CancellationToken cancellationToken, bool playbackCheckpoint) =>
        WriteAsync(connection =>
        {
            work(connection);
            return true;
        }, cancellationToken, playbackCheckpoint);

    /// <summary>
    /// Runs <paramref name="work"/> while the writing connection is closed: the queue is paused behind it, the WAL is merged
    /// into the database file and the sidecar files are gone, so the file can be renamed or replaced. The connection is
    /// opened again by the next operation. Used to switch to a restored database.
    /// </summary>
    /// <param name="work">
    /// Work that moves or replaces the database file.
    /// </param>
    /// <param name="cancellationToken">
    /// Cancels the operation while it waits in the queue.
    /// </param>
    /// <returns>
    /// A task that completes after <paramref name="work"/> has run.
    /// </returns>
    public Task RunDetachedAsync(Func<Task> work, CancellationToken cancellationToken = default)
    {
        EnsureStarted();
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var item = new WriteItem(
            async _ =>
            {
                try
                {
                    await work().ConfigureAwait(false);
                    Interlocked.Increment(ref _generation);
                    Interlocked.Increment(ref _listeningRevision);
                    completion.TrySetResult();
                }
                catch (Exception exception)
                {
                    completion.TrySetException(exception);
                }
            },
            exception => completion.TrySetException(exception),
            Detach: true);
        if (!_queue.Writer.TryWrite(item))
        {
            throw new ObjectDisposedException(nameof(LibraryDbWriter));
        }

        return completion.Task.WaitAsync(cancellationToken);
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        lock (_startLock)
        {
            _ready.TrySetException(new ObjectDisposedException(nameof(LibraryDbWriter)));
        }

        _queue.Writer.TryComplete();
        if (_consumer is not null)
        {
            await _consumer.ConfigureAwait(false);
        }
    }

    private Task<T> EnqueueAsync<T>(Func<SqliteConnection, Task<T>> work, CancellationToken cancellationToken)
    {
        EnsureStarted();
        var completion = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        var registration = cancellationToken.Register(() => completion.TrySetCanceled(cancellationToken));
        if (!_queue.Writer.TryWrite(new WriteItem(Run, exception => completion.TrySetException(exception))))
        {
            registration.Dispose();
            throw new ObjectDisposedException(nameof(LibraryDbWriter));
        }

        return completion.Task;

        async Task Run(SqliteConnection connection)
        {
            try
            {
                if (completion.Task.IsCompleted)
                {
                    return;
                }

                var result = await work(connection).ConfigureAwait(false);
                completion.TrySetResult(result);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                completion.TrySetCanceled(cancellationToken);
            }
            catch (Exception exception)
            {
                completion.TrySetException(exception);
            }
            finally
            {
                registration.Dispose();
            }
        }
    }

    private void EnsureStarted()
    {
        lock (_startLock)
        {
            _consumer ??= Task.Factory.StartNew(ConsumeAsync, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default).Unwrap();
        }
    }

    private async Task ConsumeAsync()
    {
        SqliteConnection? connection = null;
        long? looked = null;
        try
        {
            await foreach (var item in _queue.Reader.ReadAllAsync().ConfigureAwait(false))
            {
                if (item.Detach)
                {
                    if (!await TryMergeLogAsync(connection).ConfigureAwait(false))
                    {
                        // A reader still holds a snapshot: the log has committed rows the file does not. Nothing is closed or
                        // deleted, and the caller learns that the switch cannot go on.
                        item.Fail(new IOException("The write-ahead log could not be merged into the database because a reader is still open."));
                        continue;
                    }

                    connection = CloseForDetach(connection);
                    looked = null;
                    await item.Run(null!).ConfigureAwait(false);
                    continue;
                }

                try
                {
                    connection ??= _database.OpenWriteConnection();
                }
                catch (Exception exception)
                {
                    _logger.LogError(exception, "The library database could not be opened for writing.");
                    item.Fail(exception);
                    continue;
                }

                await item.Run(connection).ConfigureAwait(false);
                if (Ready.IsCompletedSuccessfully)
                {
                    looked = RefreshStatistics(connection, looked);
                }
            }
        }
        finally
        {
            connection?.Dispose();
        }
    }

    // After the start and after every few thousand changed rows; the lists read meanwhile only take longer.
    private long? RefreshStatistics(SqliteConnection connection, long? looked)
    {
        var changed = looked ?? 0;
        try
        {
            changed = connection.Scalar<long>("SELECT total_changes()");
            if (changed - looked < RowsPerLook)
            {
                return looked;
            }

            if (QueryStatistics.Refresh(connection))
            {
                _database.ClearPool();
            }

            return connection.Scalar<long>("SELECT total_changes()");
        }
        catch (Exception exception) when (exception is SqliteException or InvalidOperationException)
        {
            // Some tables may be counted already. The rest waits for the next look, so that a full disk does not hold up every write.
            _logger.LogWarning(exception, "The statistics of the library queries could not be refreshed.");
            _database.ClearPool();
            return changed;
        }
    }

    /// <summary>
    /// Merges the write-ahead log into the database file and reads the answer of the checkpoint: a reader that still holds
    /// a snapshot makes it incomplete (<c>busy</c> is 1 or fewer frames were moved than the log holds), which is not an error
    /// of the statement itself.
    /// </summary>
    private async Task<bool> TryMergeLogAsync(SqliteConnection? connection)
    {
        if (connection is null)
        {
            return true;
        }

        for (var attempt = 0; attempt < CheckpointAttempts; attempt++)
        {
            try
            {
                using var command = connection.CreateCommand();
                command.CommandText = "PRAGMA wal_checkpoint(TRUNCATE);";
                using var reader = command.ExecuteReader();
                if (!reader.Read())
                {
                    return false;
                }

                var busy = reader.GetInt32(0);
                var logFrames = reader.GetInt32(1);
                var moved = reader.GetInt32(2);
                if (busy == 0 && (logFrames < 0 || logFrames == moved))
                {
                    return true;
                }
            }
            catch (SqliteException exception)
            {
                _logger.LogWarning(exception, "The write-ahead log could not be merged before the database was detached.");
                return false;
            }

            await Task.Delay(CheckpointRetryDelay).ConfigureAwait(false);
        }

        return false;
    }

    private SqliteConnection? CloseForDetach(SqliteConnection? connection)
    {
        connection?.Dispose();
        SqliteConnection.ClearAllPools();
        foreach (var suffix in new[] { "-wal", "-shm" })
        {
            try
            {
                File.Delete(_database.Path + suffix);
            }
            catch (IOException)
            {
            }
        }

        return null;
    }

    private sealed record WriteItem(Func<SqliteConnection, Task> Run, Action<Exception> Fail, bool Detach = false);
}
